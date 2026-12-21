using System.ClientModel.Primitives;
using System.Text;
using System.Text.Json;

namespace Altlas.Core;

/// <summary>
/// Watches the SSE body of a streaming model request and reports how much of a file
/// tool's payload argument has arrived.
/// </summary>
/// <remarks>
/// The chat-client layer is far too late for this. Microsoft.Extensions.AI accumulates
/// <c>delta.tool_calls[].function.arguments</c> internally and only surfaces a complete
/// <c>FunctionCallContent</c> when the stream ends, so no wrapper above the provider can
/// see the individual arguments. This policy sits on the HTTP pipeline and parses the
/// raw events as they pass through, without changing a byte of the response.
/// </remarks>
internal sealed class ToolProgressPolicy : PipelinePolicy
{
    private readonly Action<ToolProgressInfo> _onProgress;
    private readonly Func<string, ToolProgressSpec?> _progressSpecs;

    public ToolProgressPolicy(
        Action<ToolProgressInfo> onProgress,
        Func<string, ToolProgressSpec?> progressSpecs)
    {
        _onProgress = onProgress;
        _progressSpecs = progressSpecs;
    }

    public override void Process(
        PipelineMessage message,
        IReadOnlyList<PipelinePolicy> pipeline,
        int currentIndex)
    {
        ProcessNext(message, pipeline, currentIndex);
        Attach(message);
    }

    public override async ValueTask ProcessAsync(
        PipelineMessage message,
        IReadOnlyList<PipelinePolicy> pipeline,
        int currentIndex)
    {
        await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
        Attach(message);
    }

    private void Attach(PipelineMessage message)
    {
        try
        {
            // Only streaming responses carry the argument deltas; a buffered response
            // has already been read and there is nothing left to observe.
            if (message.BufferResponse)
                return;

            if (message.Response?.ContentStream is not { } stream)
                return;

            message.Response.ContentStream = new ToolProgressStream(stream, _onProgress, _progressSpecs);
        }
        catch (Exception)
        {
            // Progress is optional: observation must never break the real request.
        }
    }
}

/// <summary>
/// Pass-through read stream that feeds every chunk to the SSE parser on its way to the
/// caller. It never buffers, filters, or rewrites data.
/// </summary>
internal sealed class ToolProgressStream : Stream
{
    private readonly Stream _inner;
    private readonly ToolProgressSseParser _parser;
    private bool _completed;

    public ToolProgressStream(
        Stream inner,
        Action<ToolProgressInfo> onProgress,
        Func<string, ToolProgressSpec?> progressSpecs)
    {
        _inner = inner;
        _parser = new ToolProgressSseParser(onProgress, progressSpecs);
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = _inner.Read(buffer, offset, count);
        Observe(buffer.AsSpan(offset, read), read == 0);
        return read;
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Observe(buffer.Span[..read], read == 0);
        return read;
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private void Observe(ReadOnlySpan<byte> bytes, bool endOfStream)
    {
        if (bytes.Length > 0)
            _parser.Feed(bytes);

        if (endOfStream && !_completed)
        {
            _completed = true;
            _parser.Complete();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _inner.Dispose();

        base.Dispose(disposing);
    }
}

/// <summary>
/// Incremental parser for the two streaming shapes the configured clients can produce:
/// Chat Completions (<c>choices[].delta.tool_calls[]</c>) and the Responses API
/// (<c>response.function_call_arguments.delta</c>).
/// </summary>
internal sealed class ToolProgressSseParser
{
    private const int EmitIntervalMs = 40;

    /// <summary>Source of the per-response prefix that keeps call keys unique.</summary>
    private static int _nextStream;

    private readonly Action<ToolProgressInfo> _onProgress;
    private readonly Func<string, ToolProgressSpec?> _progressSpecs;
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder _line = new();
    private readonly StringBuilder _data = new();
    private readonly Dictionary<string, CallState> _calls = new(StringComparer.Ordinal);

    /// <summary>
    /// Identifies this response. A tool call's key is only unique inside one response —
    /// Chat Completions numbers calls from 0 in every request — so the display would treat
    /// the first call of a later response as one it had already announced.
    /// </summary>
    private readonly string _streamId = $"r{System.Threading.Interlocked.Increment(ref _nextStream)}";

    private char[] _charBuffer = new char[1024];
    private bool _completed;

    public ToolProgressSseParser(
        Action<ToolProgressInfo> onProgress,
        Func<string, ToolProgressSpec?> progressSpecs)
    {
        _onProgress = onProgress;
        _progressSpecs = progressSpecs;
    }

    /// <summary>Feeds one raw chunk of the response body.</summary>
    public void Feed(ReadOnlySpan<byte> bytes)
    {
        try
        {
            if (bytes.IsEmpty)
                return;

            var needed = Encoding.UTF8.GetMaxCharCount(bytes.Length);
            if (_charBuffer.Length < needed)
                _charBuffer = new char[needed];

            var chars = _decoder.GetChars(bytes, _charBuffer, flush: false);
            Consume(_charBuffer.AsSpan(0, chars));
        }
        catch (Exception)
        {
            // A malformed chunk must not disturb the response stream.
        }
    }

    /// <summary>Called when the underlying stream ends; closes any pending event.</summary>
    public void Complete()
    {
        if (_completed)
            return;

        _completed = true;

        try
        {
            var chars = _decoder.GetChars(ReadOnlySpan<byte>.Empty, _charBuffer, flush: true);
            if (chars > 0)
                Consume(_charBuffer.AsSpan(0, chars));

            if (_line.Length > 0)
            {
                ProcessLine();
                _line.Clear();
            }

            DispatchData();
            CompleteAll();
        }
        catch (Exception)
        {
            // Nothing here is worth failing a turn over.
        }
    }

    private void Consume(ReadOnlySpan<char> chars)
    {
        foreach (var character in chars)
        {
            if (character == '\n')
            {
                ProcessLine();
                _line.Clear();
                continue;
            }

            _line.Append(character);
        }
    }

    private void ProcessLine()
    {
        var line = _line.ToString();
        if (line.EndsWith('\r'))
            line = line[..^1];

        if (line.Length == 0)
        {
            DispatchData();
            return;
        }

        if (!line.StartsWith("data:", StringComparison.Ordinal))
            return;

        var value = line.AsSpan(5);
        if (!value.IsEmpty && value[0] == ' ')
            value = value[1..];

        if (_data.Length > 0)
            _data.Append('\n');

        _data.Append(value);
    }

    private void DispatchData()
    {
        if (_data.Length == 0)
            return;

        var payload = _data.ToString();
        _data.Clear();

        if (payload == "[DONE]")
        {
            CompleteAll();
            return;
        }

        // Text and reasoning events dominate a streaming response and can never carry a
        // file tool call. A cheap marker check keeps the per-chunk cost to a substring
        // search instead of a full JSON parse on every token.
        if (!payload.Contains("tool_calls", StringComparison.Ordinal) &&
            !payload.Contains("function_call", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            ParseEvent(document.RootElement);
        }
        catch (JsonException)
        {
            // Keepalives and provider-specific events that are not JSON.
        }
        catch (Exception)
        {
            // Parsing is best-effort.
        }
    }

    private void ParseEvent(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return;

        // --- Chat Completions ------------------------------------------------
        if (root.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0)
        {
            var choice = choices[0];

            if (choice.ValueKind == JsonValueKind.Object &&
                choice.TryGetProperty("delta", out var delta) &&
                delta.ValueKind == JsonValueKind.Object &&
                delta.TryGetProperty("tool_calls", out var calls) &&
                calls.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in calls.EnumerateArray())
                {
                    var index = call.TryGetProperty("index", out var indexElement) &&
                                indexElement.TryGetInt32(out var parsedIndex)
                        ? parsedIndex
                        : 0;

                    string? name = null;
                    string? arguments = null;

                    if (call.TryGetProperty("function", out var function) &&
                        function.ValueKind == JsonValueKind.Object)
                    {
                        name = GetString(function, "name");
                        arguments = GetString(function, "arguments");
                    }

                    Apply($"chat:{index}", name, arguments);
                }
            }

            // An empty string is a placeholder some providers send on every chunk; completing
            // there would freeze the counter at whatever had arrived by then.
            if (choice.ValueKind == JsonValueKind.Object &&
                choice.TryGetProperty("finish_reason", out var finishReason) &&
                finishReason.ValueKind == JsonValueKind.String &&
                finishReason.GetString() is { Length: > 0 })
            {
                CompleteAll();
            }

            return;
        }

        // --- Responses API ---------------------------------------------------
        var type = GetString(root, "type");
        switch (type)
        {
            case "response.output_item.added":
            case "response.output_item.done":
                if (root.TryGetProperty("item", out var item) &&
                    item.ValueKind == JsonValueKind.Object &&
                    string.Equals(GetString(item, "type"), "function_call", StringComparison.Ordinal))
                {
                    var id = GetString(item, "id") ?? GetString(item, "call_id");
                    Apply($"resp:{id}", GetString(item, "name"), GetString(item, "arguments"));

                    if (type == "response.output_item.done")
                        Complete($"resp:{id}");
                }

                break;

            case "response.function_call_arguments.delta":
                Apply(
                    $"resp:{GetString(root, "item_id")}",
                    name: null,
                    arguments: GetString(root, "delta"));
                break;

            case "response.function_call_arguments.done":
                Complete($"resp:{GetString(root, "item_id")}");
                break;

            case "response.completed":
            case "response.done":
                CompleteAll();
                break;
        }
    }

    private void Apply(string key, string? name, string? arguments)
    {
        if (!_calls.TryGetValue(key, out var state))
        {
            state = new CallState { Id = $"{_streamId}:{key}" };
            _calls[key] = state;
        }

        if (state.Ignored)
            return;

        if (state.ToolName is null && !string.IsNullOrWhiteSpace(name))
        {
            state.ToolName = name;

            // The tool owns the observation policy: which argument names the call and which
            // carries the payload to measure. A tool without a spec is ignored entirely.
            if (_progressSpecs(name!) is not { } spec)
            {
                state.Ignored = true;
                return;
            }

            state.Spec = spec;
            state.Scanner = new PayloadLineScanner(spec.PayloadKey);
        }

        if (string.IsNullOrEmpty(arguments))
            return;

        state.Raw.Append(arguments);

        if (state.Scanner is null || state.Spec is null)
            return;

        if (state.Subject is null)
            state.Subject = TryReadStringProperty(state.Raw, state.Spec.SubjectKey);

        state.Scanner.Scan(state.Raw);

        var subjectChanged = !string.Equals(state.Subject, state.LastSubject, StringComparison.Ordinal);

        // The payload string closing is not the call closing: the model may still have fields
        // to emit after it (a `path` placed last, for one), and finishing here would freeze
        // the counter before the rest of the arguments arrive. Completion comes from the
        // stream instead — finish_reason, [DONE], or the end of the body.
        Emit(state, bypassThrottle: subjectChanged, completed: false);
    }

    private void Complete(string key)
    {
        if (_calls.TryGetValue(key, out var state))
            Emit(state, bypassThrottle: true, completed: true);
    }

    private void CompleteAll()
    {
        foreach (var state in _calls.Values)
            Emit(state, bypassThrottle: true, completed: true);
    }

    private void Emit(CallState state, bool bypassThrottle, bool completed)
    {
        if (state.Ignored || state.ToolName is null || state.Scanner is null || state.Spec is null)
            return;

        // A call reports its samples once and then closes: late argument deltas of an already
        // finished call must not reopen its display.
        if (state.Completed)
            return;

        var count = state.Spec.Unit == ToolProgressUnit.Chars
            ? state.Scanner.Chars
            : state.Scanner.Lines;
        var subject = state.Subject;
        var now = Environment.TickCount64;

        var changed = count != state.LastCount ||
                      !string.Equals(subject, state.LastSubject, StringComparison.Ordinal);

        if (!completed && !changed)
            return;

        if (!completed && !bypassThrottle &&
            state.LastEmitTicks != 0 &&
            now - state.LastEmitTicks < EmitIntervalMs)
        {
            return;
        }

        state.LastCount = count;
        state.LastSubject = subject;
        state.LastEmitTicks = now;
        state.Completed = completed;

        try
        {
            _onProgress(new ToolProgressInfo(
                state.ToolName, subject, count, completed, state.Spec.Unit, state.Id));
        }
        catch (Exception)
        {
            // The UI must not be able to break the model stream.
        }
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// Reads a complete string property from a (possibly still incomplete) argument
    /// object.
    /// </summary>
    /// <remarks>
    /// The whole buffer is examined, not just its head: the model does not always emit
    /// <c>path</c> first, and a large <c>oldString</c>/<c>newString</c> ahead of it would
    /// otherwise hide the file name for the rest of the call — leaving the call with no
    /// header and no counter at all.
    /// </remarks>
    private static string? TryReadStringProperty(StringBuilder raw, string property)
    {
        if (raw.Length == 0)
            return null;

        var text = raw.ToString();
        var token = $"\"{property}\"";
        var searchFrom = 0;

        while (true)
        {
            var found = text.IndexOf(token, searchFrom, StringComparison.Ordinal);
            if (found < 0)
                return null;

            if (IsEscaped(text, found))
            {
                searchFrom = found + 1;
                continue;
            }

            var cursor = found + token.Length;
            while (cursor < text.Length && char.IsWhiteSpace(text[cursor]))
                cursor++;

            if (cursor >= text.Length || text[cursor] != ':')
            {
                searchFrom = found + 1;
                continue;
            }

            cursor++;
            while (cursor < text.Length && char.IsWhiteSpace(text[cursor]))
                cursor++;

            if (cursor >= text.Length || text[cursor] != '"')
                return null;

            var start = cursor;
            cursor++;

            while (cursor < text.Length)
            {
                if (text[cursor] == '\\')
                {
                    cursor += 2;
                    continue;
                }

                if (text[cursor] == '"')
                    break;

                cursor++;
            }

            if (cursor >= text.Length)
                return null;

            var literal = text.Substring(start, cursor - start + 1);
            try
            {
                return JsonSerializer.Deserialize<string>(literal);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    private static bool IsEscaped(string text, int index)
        => IsEscaped(text.AsSpan(), index);

    private static bool IsEscaped(StringBuilder raw, int index)
    {
        var backslashes = 0;
        for (var i = index - 1; i >= 0 && raw[i] == '\\'; i--)
            backslashes++;

        return backslashes % 2 == 1;
    }

    private static bool IsEscaped(ReadOnlySpan<char> text, int index)
    {
        var backslashes = 0;
        for (var i = index - 1; i >= 0 && text[i] == '\\'; i--)
            backslashes++;

        return backslashes % 2 == 1;
    }

    private sealed class CallState
    {
        public string? Id;
        public string? ToolName;
        public ToolProgressSpec? Spec;
        public PayloadLineScanner? Scanner;
        public StringBuilder Raw { get; } = new();
        public string? Subject;
        public string? LastSubject;
        public int LastCount = -1;
        public long LastEmitTicks;
        public bool Completed;
        public bool Ignored;
    }

    /// <summary>
    /// Counts lines inside the JSON string value of the payload argument, one character
    /// at a time, so a chunk that splits an escape sequence is handled correctly.
    /// </summary>
    private sealed class PayloadLineScanner
    {
        private enum Phase
        {
            SeekKey,
            SeekColon,
            SeekQuote,
            InString,
            Done,
        }

        private readonly string _token;
        private Phase _phase = Phase.SeekKey;
        private int _scan;
        private int _newlines;
        private int _contentChars;
        private bool _lastWasCr;

        public PayloadLineScanner(string key) => _token = $"\"{key}\"";

        public bool IsComplete => _phase == Phase.Done;

        public int Lines => _contentChars == 0 ? 0 : _newlines + 1;

        /// <summary>Characters of payload content received so far, newlines included.</summary>
        public int Chars => _contentChars;

        public void Scan(StringBuilder raw)
        {
            while (_scan < raw.Length)
            {
                var before = _scan;

                switch (_phase)
                {
                    case Phase.SeekKey:
                        SeekKey(raw);
                        break;
                    case Phase.SeekColon:
                        SeekColon(raw);
                        break;
                    case Phase.SeekQuote:
                        SeekQuote(raw);
                        break;
                    case Phase.InString:
                        ReadString(raw);
                        break;
                    default:
                        return;
                }

                // No progress means the scanner is waiting for the rest of a token or
                // escape sequence; leave the remaining data for the next chunk.
                if (_scan == before)
                    return;
            }
        }

        private void SeekKey(StringBuilder raw)
        {
            var remaining = raw.Length - _scan;
            if (remaining < _token.Length)
                return;

            var found = raw.ToString(_scan, remaining).IndexOf(_token, StringComparison.Ordinal);
            if (found < 0)
            {
                // A partial token can only start in the last token-length-1 characters.
                _scan = Math.Max(_scan, raw.Length - (_token.Length - 1));
                return;
            }

            var absolute = _scan + found;
            if (IsEscaped(raw, absolute))
            {
                _scan = absolute + 1;
                return;
            }

            _scan = absolute + _token.Length;
            _phase = Phase.SeekColon;
        }

        private void SeekColon(StringBuilder raw)
        {
            var character = raw[_scan];
            if (char.IsWhiteSpace(character))
            {
                _scan++;
                return;
            }

            if (character == ':')
            {
                _scan++;
                _phase = Phase.SeekQuote;
                return;
            }

            _phase = Phase.SeekKey;
        }

        private void SeekQuote(StringBuilder raw)
        {
            var character = raw[_scan];
            if (char.IsWhiteSpace(character))
            {
                _scan++;
                return;
            }

            if (character == '"')
            {
                _scan++;
                _phase = Phase.InString;
                return;
            }

            _phase = Phase.SeekKey;
        }

        private void ReadString(StringBuilder raw)
        {
            while (_scan < raw.Length)
            {
                var character = raw[_scan];

                if (character == '"')
                {
                    _scan++;
                    _phase = Phase.Done;
                    return;
                }

                if (character == '\\')
                {
                    if (_scan + 1 >= raw.Length)
                        return;

                    var escaped = raw[_scan + 1];
                    if (escaped == 'u')
                    {
                        if (_scan + 5 >= raw.Length)
                            return;

                        if (TryHex4(raw, _scan + 2, out var code))
                        {
                            if (code == '\n')
                                AddNewline(cr: false);
                            else if (code == '\r')
                                AddNewline(cr: true);
                            else
                                AddContent();

                            _scan += 6;
                            continue;
                        }

                        AddContent();
                        _scan += 2;
                        continue;
                    }

                    if (escaped == 'n')
                        AddNewline(cr: false);
                    else if (escaped == 'r')
                        AddNewline(cr: true);
                    else
                        AddContent();

                    _scan += 2;
                    continue;
                }

                // Raw newlines inside a JSON string are invalid, but some providers emit
                // them anyway; treat them as the line breaks they visibly are.
                if (character == '\r')
                    AddNewline(cr: true);
                else if (character == '\n')
                    AddNewline(cr: false);
                else
                    AddContent();

                _scan++;
            }
        }

        private void AddContent()
        {
            _contentChars++;
            _lastWasCr = false;
        }

        private void AddNewline(bool cr)
        {
            if (cr)
            {
                if (!_lastWasCr)
                    _newlines++;

                _lastWasCr = true;
            }
            else
            {
                if (!_lastWasCr)
                    _newlines++;

                _lastWasCr = false;
            }

            _contentChars++;
        }

        private static bool TryHex4(StringBuilder raw, int index, out char value)
        {
            value = '\0';
            if (index + 4 > raw.Length)
                return false;

            var code = 0;
            for (var i = 0; i < 4; i++)
            {
                var character = raw[index + i];
                int digit;

                if (character >= '0' && character <= '9')
                    digit = character - '0';
                else if (character >= 'a' && character <= 'f')
                    digit = character - 'a' + 10;
                else if (character >= 'A' && character <= 'F')
                    digit = character - 'A' + 10;
                else
                    return false;

                code = code * 16 + digit;
            }

            value = (char)code;
            return true;
        }
    }
}
