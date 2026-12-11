using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Altlas.Core.Configuration;

namespace Altlas.Core;

/// <summary>What a compression pass did, for display.</summary>
/// <param name="MessagesBefore">Messages in the compressed history beforehand.</param>
/// <param name="MessagesAfter">Messages afterwards (summary is not counted).</param>
/// <param name="TokensBefore">Estimated tokens before.</param>
/// <param name="TokensAfter">Estimated tokens after.</param>
public sealed record CompressionReport(int MessagesBefore, int MessagesAfter, int TokensBefore, int TokensAfter)
{
    public int TokensSaved => Math.Max(0, TokensBefore - TokensAfter);
}

/// <summary>
/// Manages conversation history with dual storage:
/// - Original history: full messages, used for display and persistence
/// - Compressed history: what is actually sent to the LLM
///
/// Tool calls and results are stored as proper <see cref="FunctionCallContent"/> /
/// <see cref="FunctionResultContent"/> so the model sees real tool output in later turns
/// instead of a placeholder.
/// </summary>
public sealed class SessionManager
{
    /// <summary>Per-result cap when storing tool output (keeps context growth bounded).</summary>
    private const int MaxStoredResultChars = 8_000;

    private readonly List<ChatMessage> _originalHistory = new();
    private readonly List<ChatMessage> _compressedHistory = new();
    private readonly List<TranscriptEvent> _transcript = new();
    private readonly StringBuilder _pendingThinking = new();
    private readonly StringBuilder _pendingAssistant = new();
    private bool _assistantRecordedThisTurn;
    private string? _compressionSummary;
    private readonly double _compressionThreshold;
    private readonly int _maxContextTokens;

    public IReadOnlyList<ChatMessage> OriginalHistory => _originalHistory;
    public IReadOnlyList<ChatMessage> CompressedHistory => _compressedHistory;
    public string? CompressionSummary => _compressionSummary;

    /// <summary>
    /// Display-level events captured from the live turn. Persisted with the session so a
    /// resumed conversation can be replayed with the same thinking blocks and tool cards.
    /// </summary>
    public IReadOnlyList<TranscriptEvent> Transcript => _transcript;

    /// <summary>Number of compression passes performed on this session.</summary>
    public int CompressionCount { get; private set; }

    /// <summary>True once a compression summary exists.</summary>
    public bool IsCompressed => _compressionSummary is not null;

    /// <summary>Estimated tokens currently sent to the model.</summary>
    public int EstimatedTokens => EstimateTokens(_compressedHistory) + EstimateTokens(_compressionSummary);

    /// <summary>Token budget the session was created with.</summary>
    public int MaxContextTokens => _maxContextTokens;

    /// <summary>Threshold ratio at which compression kicks in.</summary>
    public double CompressionThreshold => _compressionThreshold;

    /// <summary>Ratio of the budget currently used (0.0 - 1.0+).</summary>
    public double UsageRatio => _maxContextTokens <= 0
        ? 0
        : (double)EstimatedTokens / _maxContextTokens;

    public SessionManager(double compressionThreshold = 0.7, int maxContextTokens = 128_000)
    {
        _compressionThreshold = compressionThreshold;
        _maxContextTokens = maxContextTokens;
    }

    /// <summary>
    /// Adds a user message to both original and compressed history.
    /// </summary>
    public void AddUserMessage(string content)
    {
        FlushThinking();
        FlushAssistant();
        _assistantRecordedThisTurn = false;

        var msg = new ChatMessage(ChatRole.User, content);
        _originalHistory.Add(msg);
        _compressedHistory.Add(msg);
        _transcript.Add(new TranscriptEvent(TranscriptEventKind.User, content));
    }

    /// <summary>
    /// Adds a system message to both original and compressed history. Used for
    /// background notifications that the model should react to without treating
    /// them as a user utterance.
    /// </summary>
    public void AddSystemMessage(string content)
    {
        if (string.IsNullOrEmpty(content))
            return;

        FlushThinking();
        FlushAssistant();

        var msg = new ChatMessage(ChatRole.System, content);
        _originalHistory.Add(msg);
        _compressedHistory.Add(msg);
        _transcript.Add(new TranscriptEvent(TranscriptEventKind.System, content));
    }

    /// <summary>
    /// Adds an assistant response to both histories. Empty responses are ignored.
    /// Streamed text is already recorded by <see cref="AppendAssistantText"/>; this only
    /// adds a display event when no stream was captured (for example non-interactive use).
    /// </summary>
    public void AddAssistantMessage(string content)
    {
        FlushThinking();
        FlushAssistant();

        if (!_assistantRecordedThisTurn && !string.IsNullOrEmpty(content))
            _transcript.Add(new TranscriptEvent(TranscriptEventKind.Assistant, content));

        _assistantRecordedThisTurn = false;

        if (string.IsNullOrEmpty(content))
            return;

        var msg = new ChatMessage(ChatRole.Assistant, content);
        _originalHistory.Add(msg);
        _compressedHistory.Add(msg);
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
        _assistantRecordedThisTurn = true;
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
        _assistantRecordedThisTurn = false;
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
    /// Records an assistant turn that only contains tool calls.
    /// </summary>
    /// <param name="calls">Function calls emitted by the model.</param>
    /// <param name="callIds">Generated identifiers, paired positionally with <paramref name="calls"/>.</param>
    public void AddToolCalls(IReadOnlyList<FunctionCallContent> calls, IReadOnlyList<string> callIds)
    {
        if (calls.Count == 0)
            return;

        var contents = new List<AIContent>(calls.Count);
        for (var i = 0; i < calls.Count; i++)
        {
            var id = i < callIds.Count ? callIds[i] : $"call_{i}";
            contents.Add(new FunctionCallContent(id, calls[i].Name, calls[i].Arguments));
        }

        var msg = new ChatMessage(ChatRole.Assistant, contents);
        _originalHistory.Add(msg);
        _compressedHistory.Add(msg);
    }

    /// <summary>
    /// Records tool results as a single <see cref="ChatRole.Tool"/> message.
    /// </summary>
    /// <param name="rawResults">Results in the same order as the calls they answer.</param>
    /// <param name="callIds">Identifiers matching <see cref="AddToolCalls"/>.</param>
    public void AddToolResults(IReadOnlyList<string> rawResults, IReadOnlyList<string> callIds)
    {
        if (rawResults.Count == 0)
            return;

        var contents = new List<AIContent>(rawResults.Count);
        for (var i = 0; i < rawResults.Count; i++)
        {
            var id = i < callIds.Count ? callIds[i] : $"call_{i}";
            var text = Truncate(rawResults[i]);

            contents.Add(new FunctionResultContent(id, text));
        }

        var msg = new ChatMessage(ChatRole.Tool, contents);
        _originalHistory.Add(msg);
        _compressedHistory.Add(msg);
    }

    /// <summary>
    /// Adds a tool result message (kept for compatibility with callers that only have a
    /// tool name and a result string).
    /// </summary>
    public void AddToolMessage(string toolName, string result)
    {
        var msg = new ChatMessage(ChatRole.Tool, $"[Tool: {toolName}]\n{result}");
        _originalHistory.Add(msg);
        _compressedHistory.Add(msg);
    }

    /// <summary>
    /// Gets the messages to send to the LLM (compressed history + summary if available).
    /// </summary>
    public IReadOnlyList<ChatMessage> GetMessagesForLLM()
    {
        var messages = new List<ChatMessage>();

        if (_compressionSummary != null)
        {
            messages.Add(new ChatMessage(ChatRole.System, $"[Conversation Summary]\n{_compressionSummary}"));
        }

        messages.AddRange(_compressedHistory);
        return messages;
    }

    /// <summary>
    /// Checks if compression should be triggered based on estimated token count.
    /// </summary>
    public bool ShouldCompress()
    {
        var estimatedTokens = EstimatedTokens;
        return estimatedTokens >= _maxContextTokens * _compressionThreshold;
    }

    /// <summary>
    /// Compresses the conversation history using the LLM to generate a summary.
    /// Original history is fully preserved; compressed history is replaced with summary + recent messages.
    /// </summary>
    public async Task<CompressionReport> CompressAsync(IChatClient chatClient, CancellationToken ct = default)
    {
        if (_compressedHistory.Count == 0)
            return new CompressionReport(0, 0, 0, 0);

        // Keep the last N messages uncompressed for context continuity
        // but never keep more than we have
        const int keepRecent = 4;
        var actualKeep = Math.Min(keepRecent, _compressedHistory.Count);
        var toCompress = _compressedHistory.Take(_compressedHistory.Count - actualKeep).ToList();
        var recent = _compressedHistory.Skip(_compressedHistory.Count - actualKeep).ToList();

        if (toCompress.Count == 0)
            return new CompressionReport(_compressedHistory.Count, _compressedHistory.Count, EstimatedTokens, EstimatedTokens);

        var tokensBefore = EstimatedTokens;
        var messagesBefore = _compressedHistory.Count;

        // Build the summarization prompt
        var conversationText = string.Join("\n", toCompress.Select(Describe));

        var summaryPrompt = new ChatMessage(ChatRole.System,
            "You are a conversation summarizer. Summarize the following conversation concisely, " +
            "preserving key facts, decisions, file operations, and context needed to continue the work. " +
            "Write in third person past tense. Be thorough but concise.");

        var userPrompt = new ChatMessage(ChatRole.User,
            $"Summarize this conversation:\n\n{conversationText}");

        var response = await chatClient.GetResponseAsync(
            new[] { summaryPrompt, userPrompt },
            cancellationToken: ct);

        _compressionSummary = response.Text;
        CompressionCount++;

        // Rebuild compressed history: summary + recent messages
        _compressedHistory.Clear();
        _compressedHistory.AddRange(recent);

        return new CompressionReport(messagesBefore, _compressedHistory.Count, tokensBefore, EstimatedTokens);
    }

    /// <summary>
    /// Replaces the whole history (used when resuming a persisted session).
    /// The display transcript is kept separate and replaced with <see cref="ReplaceTranscript"/>.
    /// </summary>
    public void ReplaceHistory(IEnumerable<ChatMessage> messages)
    {
        _originalHistory.Clear();
        _compressedHistory.Clear();
        _compressionSummary = null;
        CompressionCount = 0;

        foreach (var message in messages)
        {
            _originalHistory.Add(message);
            _compressedHistory.Add(message);
        }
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
        _assistantRecordedThisTurn = false;
        _compressionSummary = null;
        CompressionCount = 0;
    }

    /// <summary>Renders a message as plain text for summaries and history display.</summary>
    public static string Describe(ChatMessage message)
    {
        if (message.Contents.Count == 0)
            return message.Text ?? string.Empty;

        var sb = new StringBuilder();
        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case TextContent text when !string.IsNullOrEmpty(text.Text):
                    sb.AppendLine(text.Text);
                    break;

                case FunctionCallContent call:
                    sb.AppendLine($"[call {call.Name}({DescribeArguments(call.Arguments)})]");
                    break;

                case FunctionResultContent result:
                    sb.AppendLine($"[result: {Truncate(result.Result?.ToString() ?? string.Empty)}]");
                    break;

                default:
                    sb.AppendLine(content.GetType().Name);
                    break;
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string DescribeArguments(object? arguments)
    {
        if (arguments is null)
            return string.Empty;

        try
        {
            var json = JsonSerializer.Serialize(arguments);
            return json.Length > 200 ? json[..200] + "..." : json;
        }
        catch (JsonException)
        {
            return arguments.ToString() ?? string.Empty;
        }
    }

    private static string Truncate(string value) =>
        value.Length <= MaxStoredResultChars
            ? value
            : value[..MaxStoredResultChars] + $"\n... [truncated {value.Length - MaxStoredResultChars} chars]";

    /// <summary>
    /// Rough token estimation (1 token ~= 4 chars) across text, tool calls and results.
    /// </summary>
    public static int EstimateTokens(IReadOnlyList<ChatMessage> messages)
    {
        var chars = 0;

        foreach (var message in messages)
        {
            if (message.Contents.Count == 0)
            {
                chars += message.Text?.Length ?? 0;
                continue;
            }

            foreach (var content in message.Contents)
            {
                chars += content switch
                {
                    TextContent text => text.Text?.Length ?? 0,
                    FunctionCallContent call => (call.Name?.Length ?? 0) + DescribeArguments(call.Arguments).Length,
                    FunctionResultContent result => result.Result?.ToString()?.Length ?? 0,
                    _ => 0,
                };
            }
        }

        return Math.Max(1, chars / 4);
    }

    private static int EstimateTokens(string? text) =>
        string.IsNullOrEmpty(text) ? 0 : Math.Max(1, text.Length / 4);
}