using System.Text;
using Microsoft.Extensions.AI;
using Altlas.Core.Configuration;
using Altlas.Core.TokenCounting;

namespace Altlas.Core;

/// <summary>What a compression pass did, for display.</summary>
/// <param name="MessagesBefore">Messages in the compressed history beforehand.</param>
/// <param name="MessagesAfter">Messages afterwards (summary is not counted).</param>
/// <param name="TokensBefore">Estimated tokens before.</param>
/// <param name="TokensAfter">Estimated tokens after.</param>
public sealed record CompressionReport(int MessagesBefore, int MessagesAfter, int TokensBefore, int TokensAfter)
{
    public int TokensSaved => Math.Max(0, TokensBefore - TokensAfter);

    /// <summary>
    /// False when there was nothing old enough to compact. Callers should not report
    /// this as a successful compaction.
    /// </summary>
    public bool Performed { get; init; } = true;
}

/// <summary>
/// Thrown when a compaction pass cannot produce a usable summary. The session is left
/// untouched so a transient model failure never discards history.
/// </summary>
public sealed class CompressionException : Exception
{
    public CompressionException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Manages conversation history with dual storage:
/// - Original history: full messages, used for display and persistence
/// - Compressed history: what is actually sent to the LLM
///
/// Messages reach the original history through <see cref="SessionChatHistoryProvider"/>,
/// which stores what the agent actually produced in order: assistant text, assistant
/// tool calls with their real call ids, then the matching tool results. Tool traffic is
/// kept as proper <see cref="FunctionCallContent"/> / <see cref="FunctionResultContent"/>
/// so the model sees real tool output in later turns instead of a placeholder.
/// </summary>
public sealed class SessionManager
{
    /// <summary>
    /// Per-result cap for the flattened text kept alongside rich content (display
    /// fallback and titles). The model history keeps the full content, and request-size
    /// control is handled by <see cref="ToolResultElisionChatClient"/> at send time.
    /// </summary>
    private const int MaxDisplayResultChars = 8_000;

    private readonly ContextCompactor _compactor;

    private readonly List<ChatMessage> _originalHistory = new();

    /// <summary>
    /// Derived cache of <c>_originalHistory[_compactionThrough..]</c>: exactly what is sent
    /// to the model. Keeping it materialized avoids rebuilding the list on every read.
    /// </summary>
    private readonly List<ChatMessage> _compressedHistory = new();

    private readonly List<TranscriptEvent> _transcript = new();
    private readonly StringBuilder _pendingThinking = new();
    private readonly StringBuilder _pendingAssistant = new();
    private string? _compressionSummary;
    private int _compactionThrough;
    private readonly double _compressionThreshold;
    private readonly int _maxContextTokens;
    private readonly ITokenCounter _tokens;
    private int _fixedOverheadTokens;

    /// <summary>
    /// Size of the request most recently sent during the running turn, or -1 when no turn
    /// is in flight. Written by <see cref="RecordRequest"/> on a worker thread.
    /// </summary>
    private int _liveRequestTokens = -1;

    /// <summary>
    /// Cached history token count. Recomputing it runs the tokenizer over the whole
    /// conversation, which costs ~176 ms on a 600-message session; the status bar asks
    /// for it on every REPL iteration, so it must not be recomputed each time.
    /// </summary>
    private int? _cachedHistoryTokens;

    /// <summary>Calibration value the cache was computed with; a change invalidates it.</summary>
    private double _cachedCalibration = 1.0;

    public IReadOnlyList<ChatMessage> OriginalHistory => _originalHistory;
    public IReadOnlyList<ChatMessage> CompressedHistory => _compressedHistory;
    public string? CompressionSummary => _compressionSummary;

    /// <summary>
    /// Number of leading original messages represented by <see cref="CompressionSummary"/>.
    /// This is the durable checkpoint that survives save/load and model switches.
    /// </summary>
    public int CompactionThrough => _compactionThrough;

    /// <summary>
    /// Display-level events captured from the live turn. Persisted with the session so a
    /// resumed conversation can be replayed with the same thinking blocks and tool cards.
    /// </summary>
    public IReadOnlyList<TranscriptEvent> Transcript => _transcript;

    /// <summary>
    /// The plan the agent is working through. Owned by the session, not the tools, so a
    /// model switch, a directory switch, or a resume keeps the same list.
    /// </summary>
    public TodoList Todos { get; private set; } = new();

    /// <summary>
    /// Continues this session's plan in another one. Used when a session is rebuilt for a
    /// different model: the list object is shared, not copied, so ids stay valid, the tools
    /// keep editing it, and every listener stays attached instead of watching an orphan.
    /// </summary>
    public void AdoptTodosFrom(SessionManager source)
    {
        if (source is null || ReferenceEquals(source.Todos, Todos))
            return;

        Todos = source.Todos;
    }

    /// <summary>Number of compression passes performed on this session.</summary>
    public int CompressionCount { get; private set; }

    /// <summary>True once a compression summary exists.</summary>
    public bool IsCompressed => _compressionSummary is not null;

    /// <summary>
    /// Estimated tokens currently sent to the model: the per-request fixed overhead
    /// (system instructions and tool schemas), the summary, and the retained history.
    /// <para>
    /// Everything in this sum is resent on <em>every</em> turn — the history is not
    /// incremental — so the number grows with the conversation rather than per message.
    /// </para>
    /// <para>
    /// While a turn is running, the stored history lags behind the conversation (tool
    /// calls and results are only stored when the run ends), so this reports the payload of
    /// the latest request instead. See <see cref="RecordRequest"/>.
    /// </para>
    /// </summary>
    public int EstimatedTokens
    {
        get
        {
            var live = Volatile.Read(ref _liveRequestTokens);
            return live >= 0 ? live : _fixedOverheadTokens + HistoryTokens;
        }
    }

    /// <summary>
    /// Records the exact message list of a model request that is being sent, so
    /// <see cref="EstimatedTokens"/> follows a long tool loop request by request. Cleared
    /// once the run's messages are stored.
    /// </summary>
    public void RecordRequest(IReadOnlyList<ChatMessage> request)
        => Volatile.Write(ref _liveRequestTokens, _fixedOverheadTokens + _tokens.CountMessages(request));

    /// <summary>
    /// Token count of the request view (summary + retained history), cached until the
    /// history or the calibration factor changes.
    /// </summary>
    private int HistoryTokens
    {
        get
        {
            var calibration = _tokens.Calibration;
            if (_cachedHistoryTokens is { } cached && calibration == _cachedCalibration)
                return cached;

            var computed = _tokens.CountMessages(BuildRequestView(_compressedHistory));
            _cachedHistoryTokens = computed;
            _cachedCalibration = calibration;
            return computed;
        }
    }

    /// <summary>Drops the cached history count; call after anything that changes it.</summary>
    private void InvalidateTokenCache() => _cachedHistoryTokens = null;

    /// <summary>
    /// The exact message list that will be sent on the next request: the compaction
    /// summary (if any) followed by the retained history. Shared by
    /// <see cref="GetMessagesForLLM"/> and <see cref="EstimatedTokens"/> so the number
    /// shown always describes the payload that is actually billed.
    /// </summary>
    private List<ChatMessage> BuildRequestView(IReadOnlyList<ChatMessage> history)
    {
        var messages = new List<ChatMessage>(history.Count + 1);

        if (_compressionSummary is not null)
            messages.Add(new ChatMessage(ChatRole.System, $"[Conversation Summary]\n{_compressionSummary}"));

        messages.AddRange(history);
        return messages;
    }

    /// <summary>
    /// Token cost of the parts of every request that live outside the session history:
    /// the system instructions and the JSON schemas of every exposed tool. Set by
    /// <see cref="AgentEngine"/> once it knows the tool list.
    /// </summary>
    public int FixedOverheadTokens
    {
        get => _fixedOverheadTokens;
        set => _fixedOverheadTokens = Math.Max(0, value);
    }

    /// <summary>The counter used for every estimate in this session.</summary>
    public ITokenCounter TokenCounter => _tokens;

    /// <summary>
    /// True when estimates come from the model's real vocabulary rather than the
    /// character heuristic. Surfaced in diagnostics so a loose estimate is visible.
    /// </summary>
    public bool UsesExactTokenizer => _tokens is TiktokenTokenCounter;
    /// <summary>Token budget the session was created with.</summary>
    public int MaxContextTokens => _maxContextTokens;

    /// <summary>Threshold ratio at which compression kicks in.</summary>
    public double CompressionThreshold => _compressionThreshold;

    /// <summary>Ratio of the budget currently used (0.0 - 1.0+).</summary>
    public double UsageRatio => _maxContextTokens <= 0
        ? 0
        : (double)EstimatedTokens / _maxContextTokens;

    /// <param name="compressionThreshold">Fraction of the window at which compaction triggers.</param>
    /// <param name="maxContextTokens">Context window of the active model.</param>
    /// <param name="tokenCounter">
    /// Counter used for every estimate. When null, a tokenizer matching the model is
    /// built, falling back to the character heuristic if its vocabulary is unavailable.
    /// </param>
    /// <param name="modelId">Model id, used to pick the right tokenizer vocabulary.</param>
    public SessionManager(
        double compressionThreshold = 0.7,
        int maxContextTokens = 128_000,
        ITokenCounter? tokenCounter = null,
        string? modelId = null)
    {
        _compressionThreshold = compressionThreshold;
        _maxContextTokens = maxContextTokens;
        _tokens = tokenCounter
            ?? (ITokenCounter?)TiktokenTokenCounter.TryCreateForModel(modelId)
            ?? HeuristicTokenCounter.Instance;
        _compactor = new ContextCompactor(_tokens, _maxContextTokens);
    }

    /// <summary>
    /// Starts a turn: closes any open display block and records the prompt in the
    /// transcript. The prompt enters the model history only when the turn completes
    /// (or through <see cref="AppendPartialTurn"/> when it does not), so the transcript
    /// is the only place that has to be written up front.
    /// </summary>
    /// <param name="content">Prompt text as the user saw it.</param>
    /// <param name="kind">User or system; notifications are shown as system blocks.</param>
    public void BeginTurn(string content, TranscriptEventKind kind = TranscriptEventKind.User)
    {
        FlushThinking();
        FlushAssistant();

        if (string.IsNullOrEmpty(content))
            return;

        _transcript.Add(new TranscriptEvent(
            kind == TranscriptEventKind.System ? TranscriptEventKind.System : TranscriptEventKind.User,
            content));
    }

    /// <summary>
    /// Appends messages produced by the agent (or supplied by the caller) to both
    /// histories. Empty messages are skipped: providers reject them, and they carry no
    /// information anyway.
    /// </summary>
    public void AppendHistory(IEnumerable<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            if (IsEmpty(message))
                continue;

            _originalHistory.Add(message);
            _compressedHistory.Add(message);
            InvalidateTokenCache();
        }

        Volatile.Write(ref _liveRequestTokens, -1);
    }

    /// <summary>
    /// True when a message carries nothing worth sending: no contents at all, or only
    /// blank text/reasoning parts. Providers reject those, and they add no information.
    /// </summary>
    private static bool IsEmpty(ChatMessage message)
    {
        if (message.Contents.Count == 0)
            return string.IsNullOrEmpty(message.Text);

        return message.Contents.All(content => content switch
        {
            TextContent text => string.IsNullOrEmpty(text.Text),
            TextReasoningContent reasoning => string.IsNullOrEmpty(reasoning.Text),
            _ => false,
        });
    }

    /// <summary>
    /// Records a turn that ended without a successful model result (cancelled, stopped at
    /// the turn limit, or failed): the prompt plus whatever the agent produced before it
    /// stopped. Tool calls without a matching result get one, because an unanswered tool
    /// call makes every later request fail.
    /// </summary>
    /// <param name="input">The prompt message that was sent to the agent.</param>
    /// <param name="turnMessages">Assistant/tool messages collected from the stream.</param>
    /// <param name="unansweredResult">Text stored for tool calls that never returned.</param>
    public void AppendPartialTurn(
        ChatMessage input,
        IReadOnlyList<ChatMessage> turnMessages,
        string unansweredResult)
    {
        AppendHistory([input]);
        AppendHistory(turnMessages);
        AnswerUnfinishedToolCalls(unansweredResult);
    }

    /// <summary>
    /// Adds results for tool calls that were requested but never answered. Only the last
    /// assistant message can be unfinished (earlier rounds always got their results), and
    /// the results are inserted directly after it so the call/result pairing the provider
    /// requires still holds. Earlier, complete turns are left alone.
    /// </summary>
    private void AnswerUnfinishedToolCalls(string unansweredResult)
    {
        var assistantIndex = -1;
        for (var i = _originalHistory.Count - 1; i >= 0; i--)
        {
            var message = _originalHistory[i];
            if (message.Role == ChatRole.User)
                break;

            if (message.Role == ChatRole.Assistant &&
                message.Contents.Any(content => content is FunctionCallContent))
            {
                assistantIndex = i;
                break;
            }
        }

        if (assistantIndex < 0)
            return;

        var answered = new HashSet<string>(StringComparer.Ordinal);
        for (var i = assistantIndex + 1; i < _originalHistory.Count; i++)
        {
            foreach (var content in _originalHistory[i].Contents)
            {
                if (content is FunctionResultContent result && !string.IsNullOrEmpty(result.CallId))
                    answered.Add(result.CallId);
            }
        }

        var missing = _originalHistory[assistantIndex].Contents
            .OfType<FunctionCallContent>()
            .Where(call => !answered.Contains(call.CallId))
            .Select(call => (AIContent)new FunctionResultContent(call.CallId, unansweredResult))
            .ToList();

        if (missing.Count == 0)
            return;

        _originalHistory.Insert(assistantIndex + 1, new ChatMessage(ChatRole.Tool, missing));

        // Keep the compaction checkpoint pointing at the same message when the inserted
        // result lands inside the compacted prefix (cannot happen in practice, since a
        // partial turn is always the newest one, but a corrupt checkpoint is worse).
        if (assistantIndex < _compactionThrough)
            _compactionThrough++;

        RebuildCompressedHistory();
    }

    // ------------------------------------------------------------- transcript

    /// <summary>
    /// Appends streamed assistant text to the current answer block. A tool call, thinking
    /// block, or new turn closes the block, matching how the live UI groups bubbles.
    /// </summary>
    public void AppendAssistantText(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
            return;

        FlushThinking();
        _pendingAssistant.Append(chunk);
    }

    /// <summary>
    /// Appends streamed reasoning to the current thinking block.
    /// </summary>
    public void AppendThinking(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
            return;

        FlushAssistant();
        _pendingThinking.Append(chunk);
    }

    /// <summary>Closes any open streaming block at the end of a turn.</summary>
    public void FinishTurn()
    {
        FlushThinking();
        FlushAssistant();
        Volatile.Write(ref _liveRequestTokens, -1);
    }

    /// <summary>Records a tool call. Called from the runtime's tool observer.</summary>
    public void RecordToolCall(ToolCallInfo call)
    {
        FlushThinking();
        FlushAssistant();
        _transcript.Add(new TranscriptEvent(
            TranscriptEventKind.ToolCall,
            call.ArgumentSummary,
            ToolName: call.ToolName));
    }

    /// <summary>Records a finished tool call, keeping its display metadata.</summary>
    public void RecordToolResult(ToolResultInfo result)
    {
        _transcript.Add(new TranscriptEvent(
            TranscriptEventKind.ToolResult,
            Truncate(result.RawResult),
            ToolName: result.ToolName,
            Summary: result.Summary,
            ElapsedMilliseconds: (long)result.Elapsed.TotalMilliseconds,
            Outcome: result.Outcome));
    }

    /// <summary>Replaces the display transcript (used when loading a persisted session).</summary>
    public void ReplaceTranscript(IEnumerable<TranscriptEvent> events)
    {
        _transcript.Clear();
        _transcript.AddRange(events);
        _pendingThinking.Clear();
        _pendingAssistant.Clear();
    }

    private void FlushThinking()
    {
        if (_pendingThinking.Length == 0)
            return;

        _transcript.Add(new TranscriptEvent(
            TranscriptEventKind.Thinking,
            _pendingThinking.ToString()));
        _pendingThinking.Clear();
    }

    private void FlushAssistant()
    {
        if (_pendingAssistant.Length == 0)
            return;

        _transcript.Add(new TranscriptEvent(
            TranscriptEventKind.Assistant,
            _pendingAssistant.ToString()));
        _pendingAssistant.Clear();
    }

    /// <summary>
    /// Gets the messages to send to the LLM (compressed history + summary if available).
    /// </summary>
    public IReadOnlyList<ChatMessage> GetMessagesForLLM() => BuildRequestView(_compressedHistory);

    /// <summary>
    /// True when compression should be triggered based on estimated token count.
    /// </summary>
    /// <param name="pendingMessage">
    /// The message about to be sent on this turn. It is not in the history yet — the
    /// history provider appends it only once the run completes — so without it the check
    /// always describes the previous turn's payload and systematically under-reports by
    /// one message. Pass the outgoing prompt to make the decision reflect what is
    /// actually about to be billed.
    /// </param>
    public bool ShouldCompress(ChatMessage? pendingMessage = null)
    {
        var estimatedTokens = EstimatedTokens;

        if (pendingMessage is not null)
            estimatedTokens += _tokens.CountMessage(pendingMessage);

        return estimatedTokens >= _maxContextTokens * _compressionThreshold;
    }
    /// <summary>
    /// Compresses the conversation history using the LLM to generate a summary.
    /// Original history is fully preserved; the checkpoint advances over the older
    /// messages and the retained tail (plus the summary) becomes what is sent to the model.
    /// </summary>
    public Task<CompressionReport> CompressAsync(IChatClient chatClient, CancellationToken ct = default)
        => CompressAsync(chatClient, focus: null, ct);

    /// <summary>
    /// Compresses the conversation, optionally steering the summary toward a topic.
    /// </summary>
    /// <param name="chatClient">Client used for the summarization request.</param>
    /// <param name="focus">Optional focus instruction, e.g. "keep the API migration details".</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<CompressionReport> CompressAsync(
        IChatClient chatClient,
        string? focus,
        CancellationToken ct = default)
    {
        var tokensBefore = EstimatedTokens;
        var messagesBefore = _compressedHistory.Count;

        if (_compressedHistory.Count == 0)
            return NoOp(messagesBefore, tokensBefore);

        // Choose how much of the tail to keep verbatim, then move the cut back to a
        // real turn boundary so the model never receives an orphaned tool result.
        var keepBudget = _compactor.CalculateKeepBudget();
        var cut = ContextCompactor.FindSafeCut(_originalHistory, _compactionThrough, keepBudget, _tokens);

        if (cut <= _compactionThrough)
            return NoOp(messagesBefore, tokensBefore);

        var toCompress = new List<ChatMessage>(cut - _compactionThrough);
        for (var i = _compactionThrough; i < cut; i++)
            toCompress.Add(_originalHistory[i]);

        var summary = await _compactor.SummarizeAsync(chatClient, _compressionSummary, toCompress, focus, ct);
        summary = _compactor.ValidateSummary(summary);

        _compressionSummary = summary;
        _compactionThrough = cut;
        CompressionCount++;
        RebuildCompressedHistory();

        return new CompressionReport(messagesBefore, _compressedHistory.Count, tokensBefore, EstimatedTokens);
    }

    private CompressionReport NoOp(int messages, int tokens) =>
        new(messages, messages, tokens, tokens) { Performed = false };

    /// <summary>
    /// Restores a history together with its compaction checkpoint. Used when loading a
    /// persisted session or rebuilding the manager for a different context window.
    /// </summary>
    /// <param name="messages">Full original history.</param>
    /// <param name="summary">Summary covering the first <paramref name="compactionThrough"/> messages.</param>
    /// <param name="compactionThrough">Checkpoint index into <paramref name="messages"/>.</param>
    /// <param name="compressionCount">Number of compactions already performed.</param>
    public void Restore(
        IEnumerable<ChatMessage> messages,
        string? summary,
        int compactionThrough,
        int compressionCount = 0)
    {
        _originalHistory.Clear();
        _originalHistory.AddRange(messages);

        _compressionSummary = string.IsNullOrWhiteSpace(summary) ? null : summary.Trim();
        _compactionThrough = _compressionSummary is null
            ? 0
            : Math.Clamp(compactionThrough, 0, _originalHistory.Count);

        // A summary that covers nothing would be sent alongside the full history, so
        // treat a malformed checkpoint as absent.
        if (_compressionSummary is not null && _compactionThrough <= 0)
        {
            _compressionSummary = null;
            _compactionThrough = 0;
        }

        CompressionCount = _compressionSummary is null ? 0 : Math.Max(0, compressionCount);
        RebuildCompressedHistory();
    }

    /// <summary>Rebuilds the derived compressed view from the checkpoint.</summary>
    private void RebuildCompressedHistory()
    {
        _compressedHistory.Clear();
        for (var i = _compactionThrough; i < _originalHistory.Count; i++)
            _compressedHistory.Add(_originalHistory[i]);

        InvalidateTokenCache();
    }

    /// <summary>
    /// Clears all history.
    /// </summary>
    public void Clear()
    {
        _originalHistory.Clear();
        _compressedHistory.Clear();
        _transcript.Clear();
        _pendingThinking.Clear();
        _pendingAssistant.Clear();
        _compressionSummary = null;
        _compactionThrough = 0;
        CompressionCount = 0;
        Todos.Clear();
        InvalidateTokenCache();
    }

    /// <summary>Renders a message as plain text for summaries and history display.</summary>
    public static string Describe(ChatMessage message)
        => MessageText.Describe(message, MaxDisplayResultChars, int.MaxValue);

    private static string Truncate(string value) => MessageText.Truncate(value, MaxDisplayResultChars);

    /// <summary>
    /// Token estimate across a message list, including the per-message framing overhead
    /// that providers bill but never expose in <see cref="ChatMessage.Text"/>.
    /// <para>
    /// This overload uses the character heuristic so it stays callable without a session.
    /// Prefer <see cref="ITokenCounter.CountMessages"/> on <see cref="TokenCounter"/>,
    /// which uses the model's real vocabulary.
    /// </para>
    /// </summary>
    public static int EstimateTokens(IReadOnlyList<ChatMessage> messages)
        => HeuristicTokenCounter.Instance.CountMessages(messages);

    /// <summary>Token estimate for a single message via the character heuristic.</summary>
    public static int EstimateTokens(ChatMessage message)
        => HeuristicTokenCounter.Instance.CountMessage(message);

    /// <summary>Token estimate for a plain string via the character heuristic.</summary>
    public static int EstimateTextTokens(string? text)
        => HeuristicTokenCounter.Instance.CountText(text);

}
