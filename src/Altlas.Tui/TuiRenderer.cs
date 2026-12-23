using System.Text;
using System.Text.RegularExpressions;
using Altlas.Core;
using Altlas.Markdown;
using Altlas.Ui;

namespace Altlas.Tui;

/// <summary>
/// Presents the REPL transcript through <see cref="TuiHost"/>. Completed output is printed above
/// the live region (native scrollback); the open Markdown block and the rate-limit countdown
/// stream into the preview. Thread-safe: turns and subagents may report from worker threads.
/// </summary>
public sealed class TuiRenderer : IRenderer
{
    private static readonly TimeSpan MinimumIndent = TimeSpan.FromMilliseconds(1);

    // Shared text paths may still carry SGR/CSI sequences from the ANSI-era renderers; the
    // live region cannot interpret them, so they are removed before printing.
    private static readonly Regex AnsiSequence = new(@"\x1b\[[0-9;?]*[A-Za-z]", RegexOptions.Compiled);

    private readonly TuiHost _host;
    private readonly object _gate = new();
    private readonly IncrementalMarkdownParser _answer = new();
    private readonly IncrementalMarkdownParser _thinking = new();
    private readonly List<(string ToolName, string Subject)> _announcedCalls = new();
    private readonly HashSet<string> _progressHeaders = new(StringComparer.Ordinal);
    private readonly StringBuilder _partial = new();
    private bool _thinkingActive;
    private bool _answerActive;
    private RateLimitState? _rateLimit;
    private bool _disposed;

    public TuiRenderer(TuiHost host, ConsoleCapabilities capabilities)
    {
        _host = host;
        Capabilities = capabilities;
        Theme = new Theme(capabilities);
    }

    /// <summary>The inline host only runs on an attached terminal, so input is always readable here.</summary>
    public bool Interactive => true;

    public ConsoleCapabilities Capabilities { get; }

    public Theme Theme { get; }

    // Leave the last column for the transcript scroll bar so wrapped text and box borders stay visible.
    private int Width => Math.Max(20, Capabilities.Width - 1);

    // --------------------------------------------------------------- layout

    public void Rule(string title)
    {
        var bar = Theme.BoxHorizontal;
        var width = Math.Min(Width, 60);
        var text = string.IsNullOrEmpty(title)
            ? Repeat(bar, width)
            : $"{bar}{bar} {title} ".PadRight(width, bar[0]);
        Emit(Line(text, TextRole.Muted));
    }

    public void Table(string? title, IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows)
    {
        var widths = new int[headers.Count];
        for (var i = 0; i < headers.Count; i++)
            widths[i] = DisplayWidth.Of(headers[i]);

        foreach (var row in rows)
            for (var i = 0; i < Math.Min(row.Count, widths.Length); i++)
                widths[i] = Math.Max(widths[i], DisplayWidth.Of(row[i]));

        var lines = new List<StyledLine>();
        if (!string.IsNullOrEmpty(title))
            lines.Add(Line(title, TextRole.Accent, TextStyle.Bold));

        lines.Add(TableRow(headers, widths, TextRole.Accent, TextStyle.Bold));
        lines.Add(Line(string.Join("  ", widths.Select(w => Repeat(Theme.BoxHorizontal, w))), TextRole.Muted));
        lines.AddRange(rows.Select(row => TableRow(row, widths, TextRole.Body, TextStyle.None)));

        Emit(lines.ToArray());
    }

    // ----------------------------------------------------------- turn lifecycle

    public void TurnStarted()
    {
        lock (_gate)
        {
            _announcedCalls.Clear();
        }
    }

    public void TurnEnded()
    {
        lock (_gate)
        {
            CloseStreamsLocked();
            EndRateLimitLocked();
            if (_partial.Length > 0)
            {
                var pending = _partial.ToString();
                _partial.Clear();
                Emit(Line(pending, TextRole.Body));
            }
        }
    }

    /// <summary>
    /// Inline prompts already live in the terminal's live region, so there is no spinner or
    /// activity line to suspend.
    /// </summary>
    public IDisposable BeginPrompt() => NoScope.Instance;

    // ------------------------------------------------------------ reasoning / answer

    public void ThinkingStarted()
    {
        lock (_gate)
        {
            StartThinkingLocked();
        }
    }

    public void ThinkingChunk(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
            return;

        lock (_gate)
        {
            if (_disposed)
                return;

            EndRateLimitLocked();
            StartThinkingLocked();
            ApplyEvents(_thinking.Write(chunk), TextRole.Muted);
            ShowOpenBlock(_thinking, TextRole.Muted);
        }
    }

    public void ThinkingEnded()
    {
        lock (_gate)
        {
            EndThinkingLocked();
        }
    }

    public void AnswerChunk(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
            return;

        lock (_gate)
        {
            if (_disposed)
                return;

            EndThinkingLocked();
            EndRateLimitLocked();

            if (!_answerActive)
            {
                _answerActive = true;
                Emit(StyledLine.Empty);
            }

            ApplyEvents(_answer.Write(chunk), TextRole.Body);
            ShowOpenBlock(_answer, TextRole.Body);
        }
    }

    public void AnswerEnded()
    {
        lock (_gate)
        {
            EndAnswerLocked();
        }
    }

    // ------------------------------------------------------------------ tools

    public void ToolCall(string toolName, string argumentSummary)
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            CloseStreamsLocked();
            EndRateLimitLocked();

            // Live progress may already have printed this call's header; the invocation must not
            // print a second identical line for it.
            if (ConsumeAnnouncedCallLocked(toolName, argumentSummary))
                return;

            Emit(ToolLine(toolName, argumentSummary));
        }
    }

    public void ToolProgress(ToolProgressInfo progress)
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            EndRateLimitLocked();
            var callId = progress.CallId ?? $"{progress.ToolName}:{progress.Subject ?? string.Empty}";

            if (!_progressHeaders.Contains(callId))
            {
                // The header waits for the subject, so the counter below always belongs to a named call.
                if (progress.Subject is not { Length: > 0 })
                    return;

                CloseStreamsLocked();
                Emit(ToolLine(progress.ToolName, progress.Subject));
                _progressHeaders.Add(callId);
                _announcedCalls.Add((progress.ToolName, progress.Subject));
            }

            _host.SetPreview([Line($"  {FormatProgressCount(progress.Count, progress.Unit)}", TextRole.Muted)]);

            if (progress.Completed)
            {
                _host.SetPreview(Array.Empty<StyledLine>());

                // The finished count stays in the transcript with a tick, so the user can still see
                // how much was written. Only calls whose header was printed have a count to keep.
                if (_progressHeaders.Remove(callId) && progress.Count > 0)
                {
                    Emit(new StyledLine([
                        new StyledSpan($"  {FormatProgressCount(progress.Count, progress.Unit)} ", TextRole.Muted),
                        new StyledSpan(Theme.ResultOk.TrimEnd(), TextRole.Success, TextStyle.Bold),
                    ]));
                }
            }
        }
    }

    public void ToolResult(string toolName, string summary, TimeSpan elapsed, ToolOutcome outcome)
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            EndRateLimitLocked();
            var success = outcome == ToolOutcome.Success;
            var displayName = ToolDisplay.ShortName(toolName);
            var body = string.IsNullOrEmpty(summary) ? displayName : $"{displayName}: {summary}";

            var spans = new List<StyledSpan>
            {
                new(success ? Theme.ResultOk.TrimEnd() : Theme.ResultFail.TrimEnd(),
                    success ? TextRole.Success : TextRole.Error,
                    TextStyle.Bold),
                new(" "),
                new(body, TextRole.Muted),
            };

            if (elapsed >= MinimumIndent)
            {
                spans.Add(new StyledSpan(" "));
                spans.Add(new StyledSpan($"({FormatElapsed(elapsed)})", TextRole.Muted));
            }

            Emit(new StyledLine(spans));
        }
    }

    public void TodoList(TodoSnapshot todos, bool detailed)
    {
        // A quiet refresh only speaks when the plan is finished; the status line already shows progress.
        if (!detailed && !todos.AllCompleted)
            return;

        lock (_gate)
        {
            CloseStreamsLocked();

            if (todos.IsEmpty)
            {
                Emit(Line("Todo list cleared", TextRole.Accent, TextStyle.Bold));
                return;
            }

            var lines = new List<StyledLine>
            {
                Line($"Todo list ({TodoDisplay.Summary(todos)})", TextRole.Accent, TextStyle.Bold),
            };

            foreach (var item in todos.Items)
            {
                var text = $"  {TodoDisplay.Line(item)}";
                lines.Add(item.Status switch
                {
                    TodoStatus.InProgress => Line(text, TextRole.Warning, TextStyle.Bold),
                    _ => Line(text, TextRole.Muted),
                });
            }

            Emit(lines.ToArray());
        }
    }

    public void RateLimitRetry(RateLimitRetryInfo info)
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            CloseStreamsLocked();
            EndRateLimitLocked();

            var now = DateTimeOffset.UtcNow;
            var state = new RateLimitState(info, now + info.Delay);
            state.Timer = new System.Threading.Timer(OnRateLimitTick, state, RateLimitCountdown.PollInterval, RateLimitCountdown.PollInterval);
            _rateLimit = state;
            state.LastText = RateLimitCountdown.Text(info, state.Deadline, now);
            _host.SetPreview([Line(state.LastText, TextRole.Warning)]);
        }
    }

    // --------------------------------------------------------------- messages

    public void Info(string message) => Message(message, Theme.Accent.TrimEnd(), TextRole.Accent, TextRole.Body);

    public void Success(string message) => Message(message, Theme.ResultOk.TrimEnd(), TextRole.Success, TextRole.Body);

    public void Warn(string message) => Message(message, Theme.ResultWarn.TrimEnd(), TextRole.Warning, TextRole.Warning);

    public void Error(string message) => Message(message, Theme.ResultFail.TrimEnd(), TextRole.Error, TextRole.Error);

    public void UserMessage(string input)
    {
        var glyph = Theme.Prompt.TrimEnd();
        var lines = (input ?? string.Empty).Split('\n');
        var output = new StyledLine[lines.Length];
        for (var i = 0; i < lines.Length; i++)
        {
            var text = lines[i].TrimEnd('\r');
            var spans = new List<StyledSpan>();
            if (i == 0)
            {
                if (glyph.Length > 0)
                {
                    spans.Add(new StyledSpan(glyph, TextRole.User, TextStyle.Bold));
                    spans.Add(new StyledSpan(" "));
                }
            }
            else
            {
                spans.Add(new StyledSpan("  "));
            }

            spans.Add(new StyledSpan(text, TextRole.User));
            output[i] = new StyledLine(spans);
        }

        Emit(output);
    }

    public void Write(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        lock (_gate)
        {
            if (_disposed)
                return;

            // Output is committed one whole line at a time, so text written without a newline
            // waits here for its line to finish (or for the end of the turn).
            var parts = (_partial.ToString() + AnsiSequence.Replace(text, string.Empty)).Split('\n');
            for (var i = 0; i < parts.Length - 1; i++)
                Emit(Line(parts[i].TrimEnd('\r'), TextRole.Body));

            _partial.Clear().Append(parts[^1]);
        }
    }

    public void WriteLine(string text = "") => Write(text + "\n");

    /// <summary>Output is committed when its line completes; nothing is buffered beyond that.</summary>
    public void Flush()
    {
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            EndRateLimitLocked();
        }
    }

    // ----------------------------------------------------------- internals

    private void Message(string message, string glyph, TextRole glyphRole, TextRole textRole)
    {
        var lines = AnsiSequence.Replace(message ?? string.Empty, string.Empty).Split('\n');
        var output = new StyledLine[lines.Length];
        for (var i = 0; i < lines.Length; i++)
        {
            var text = lines[i].TrimEnd('\r');
            output[i] = i == 0
                ? new StyledLine([new StyledSpan(glyph, glyphRole, TextStyle.Bold), new StyledSpan(" "), new StyledSpan(text, textRole)])
                : new StyledLine([new StyledSpan("  "), new StyledSpan(text, textRole)]);
        }

        Emit(output);
    }

    /// <summary>Prints lines above the live region. Caller holds <see cref="_gate"/> or is the public entry point.</summary>
    private void Emit(params StyledLine[] lines)
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            EndRateLimitLocked();
            _host.Print(lines);
        }
    }

    private void StartThinkingLocked()
    {
        if (_thinkingActive)
            return;

        _thinkingActive = true;
        Emit(Line(Theme.ThinkingOpen, TextRole.Accent));
    }

    private void EndThinkingLocked()
    {
        if (!_thinkingActive)
            return;

        _thinkingActive = false;
        ApplyEvents(_thinking.Flush(), TextRole.Muted);
        _host.SetPreview(Array.Empty<StyledLine>());
        Emit(StyledLine.Empty, Line(Theme.ThinkingClose, TextRole.Accent));
    }

    private void EndAnswerLocked()
    {
        if (!_answerActive)
            return;

        _answerActive = false;
        ApplyEvents(_answer.Flush(), TextRole.Body);
        _host.SetPreview(Array.Empty<StyledLine>());
        Emit(StyledLine.Empty);
    }

    /// <summary>Closes the reasoning and answer blocks so a tool line or notice lands after them.</summary>
    private void CloseStreamsLocked()
    {
        EndThinkingLocked();
        EndAnswerLocked();
    }

    private void ApplyEvents(IReadOnlyList<MarkdownBlockEvent> events, TextRole role)
    {
        foreach (var ev in events)
        {
            if (ev.Kind == MarkdownEventKind.Completed)
                _host.Print(MarkdownLineConverter.Convert(ev.Block, Theme, Width, role));
        }
    }

    private void ShowOpenBlock(IncrementalMarkdownParser parser, TextRole role)
    {
        var block = parser.Preview;
        _host.SetPreview(block is null
            ? Array.Empty<StyledLine>()
            : MarkdownLineConverter.Convert(block, Theme, Width, role));
    }

    private bool ConsumeAnnouncedCallLocked(string toolName, string argumentSummary)
    {
        for (var i = 0; i < _announcedCalls.Count; i++)
        {
            var (name, subject) = _announcedCalls[i];
            if (!string.Equals(name, toolName, StringComparison.Ordinal))
                continue;

            if (!SamePath(subject, argumentSummary))
                continue;

            _announcedCalls.RemoveAt(i);
            return true;
        }

        return false;
    }

    private static bool SamePath(string announced, string summary)
    {
        var left = NormalizeSubject(announced);
        var right = NormalizeSubject(summary);

        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase))
            return true;

        return left.EndsWith("/" + right, StringComparison.OrdinalIgnoreCase) ||
               right.EndsWith("/" + left, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Drops the detail a tool may append to its call line ("(all)", "(179 lines)"), which the
    /// live header does not carry, so the two still compare equal.
    /// </summary>
    private static string NormalizeSubject(string subject)
    {
        var text = subject.Replace('\\', '/').Trim();
        var detail = text.LastIndexOf(" (", StringComparison.Ordinal);
        if (detail > 0 && text.EndsWith(')'))
            text = text[..detail].TrimEnd();

        return text;
    }

    private void OnRateLimitTick(object? state)
    {
        lock (_gate)
        {
            if (_disposed || state is not RateLimitState current || !ReferenceEquals(current, _rateLimit))
                return;

            var now = DateTimeOffset.UtcNow;
            if (now >= current.Deadline)
            {
                EndRateLimitLocked();
                Emit(Line($"{Theme.ResultWarn.TrimEnd()} {current.Info.ToNotice()}", TextRole.Warning));
                return;
            }

            var text = RateLimitCountdown.Text(current.Info, current.Deadline, now);
            if (string.Equals(text, current.LastText, StringComparison.Ordinal))
                return;

            current.LastText = text;
            _host.SetPreview([Line(text, TextRole.Warning)]);
        }
    }

    /// <summary>Stops the countdown and clears its preview row. Caller holds <see cref="_gate"/>.</summary>
    private void EndRateLimitLocked()
    {
        if (_rateLimit is null)
            return;

        _rateLimit.Timer?.Dispose();
        _rateLimit = null;
        _host.SetPreview(Array.Empty<StyledLine>());
    }

    private StyledLine ToolLine(string toolName, string argumentSummary)
    {
        var spans = new List<StyledSpan>
        {
            // No leading indent: the result icon below starts at column 0, so the call arrow lines up.
            // Read tools return data to the agent (left); action tools take input (right).
            new(IsReadTool(toolName) ? Theme.ToolArrowOut : Theme.ToolArrowIn, TextRole.Accent, TextStyle.Bold),
            new(" "),
            new(ToolDisplay.ShortName(toolName), TextRole.Body, TextStyle.Bold),
        };

        if (!string.IsNullOrEmpty(argumentSummary))
        {
            spans.Add(new StyledSpan(" "));
            spans.Add(new StyledSpan(argumentSummary, TextRole.Muted));
        }

        return new StyledLine(spans);
    }

    private static readonly HashSet<string> ReadTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "ListDirectory",
        "Glob",
        "Grep",
        "ReadFile",
        "WebFetch",
        "GetBackgroundCommandOutput",
        "ListBackgroundCommands",
        "ListSubagents",
        "TodoList",
    };

    /// <summary>Read-only tools flow data out to the agent; everything else takes agent input.</summary>
    private static bool IsReadTool(string toolName) => ReadTools.Contains(toolName);

    private StyledLine TableRow(IReadOnlyList<string> cells, int[] widths, TextRole role, TextStyle style)
    {
        var spans = new List<StyledSpan>();
        for (var i = 0; i < widths.Length; i++)
        {
            if (i > 0)
                spans.Add(new StyledSpan("  "));

            var cell = i < cells.Count ? cells[i] : string.Empty;
            var padding = Math.Max(0, widths[i] - DisplayWidth.Of(cell));
            spans.Add(new StyledSpan(cell + new string(' ', padding), role, style));
        }

        return new StyledLine(spans);
    }

    private static string FormatProgressCount(int count, ToolProgressUnit unit)
    {
        if (count <= 0)
            return "…";

        return unit switch
        {
            ToolProgressUnit.Chars => $"{count} chars",
            _ => $"{count} line{(count == 1 ? string.Empty : "s")}",
        };
    }

    private static string FormatElapsed(TimeSpan elapsed) =>
        elapsed.TotalSeconds < 1
            ? $"{elapsed.TotalMilliseconds:0}ms"
            : elapsed.TotalSeconds < 60
                ? $"{elapsed.TotalSeconds:0.#}s"
                : $"{(int)elapsed.TotalMinutes}m{elapsed.Seconds:00}s";

    private static string Repeat(string glyph, int count) =>
        string.Concat(Enumerable.Repeat(glyph, Math.Max(1, count)));

    private static StyledLine Line(string text, TextRole role, TextStyle style = TextStyle.None) =>
        StyledLine.Of(text, role, style);

    private sealed class RateLimitState(RateLimitRetryInfo info, DateTimeOffset deadline)
    {
        public RateLimitRetryInfo Info { get; } = info;

        public DateTimeOffset Deadline { get; } = deadline;

        public System.Threading.Timer? Timer { get; set; }

        public string LastText { get; set; } = string.Empty;
    }

    private sealed class NoScope : IDisposable
    {
        public static readonly NoScope Instance = new();

        public void Dispose()
        {
        }
    }
}
