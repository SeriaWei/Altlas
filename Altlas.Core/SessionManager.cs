using Microsoft.Extensions.AI;
using Altlas.Core.Configuration;

namespace Altlas.Core;

/// <summary>
/// Manages conversation history with dual storage:
/// - Original history: full messages for user display
/// - Compressed history: compacted messages sent to LLM
/// </summary>
public sealed class SessionManager
{
    private readonly List<ChatMessage> _originalHistory = new();
    private readonly List<ChatMessage> _compressedHistory = new();
    private string? _compressionSummary;
    private readonly double _compressionThreshold;
    private readonly int _maxContextTokens;

    public IReadOnlyList<ChatMessage> OriginalHistory => _originalHistory;
    public IReadOnlyList<ChatMessage> CompressedHistory => _compressedHistory;
    public string? CompressionSummary => _compressionSummary;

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
        var msg = new ChatMessage(ChatRole.User, content);
        _originalHistory.Add(msg);
        _compressedHistory.Add(msg);
    }

    /// <summary>
    /// Adds an assistant response to both histories.
    /// </summary>
    public void AddAssistantMessage(string content)
    {
        var msg = new ChatMessage(ChatRole.Assistant, content);
        _originalHistory.Add(msg);
        _compressedHistory.Add(msg);
    }

    /// <summary>
    /// Adds a tool result message.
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
        var estimatedTokens = EstimateTokens(_compressedHistory);
        return estimatedTokens >= _maxContextTokens * _compressionThreshold;
    }

    /// <summary>
    /// Compresses the conversation history using the LLM to generate a summary.
    /// Original history is fully preserved; compressed history is replaced with summary + recent messages.
    /// </summary>
    public async Task CompressAsync(IChatClient chatClient, CancellationToken ct = default)
    {
        if (_compressedHistory.Count == 0) return;

        // Keep the last N messages uncompressed for context continuity
        // but never keep more than we have
        const int keepRecent = 4;
        var actualKeep = Math.Min(keepRecent, _compressedHistory.Count);
        var toCompress = _compressedHistory.Take(_compressedHistory.Count - actualKeep).ToList();
        var recent = _compressedHistory.Skip(_compressedHistory.Count - actualKeep).ToList();

        if (toCompress.Count == 0) return;

        // Build the summarization prompt
        var conversationText = string.Join("\n", toCompress.Select(m =>
            $"{m.Role}: {m.Text}"));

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

        // Rebuild compressed history: summary + recent messages
        _compressedHistory.Clear();
        _compressedHistory.AddRange(recent);
    }

    /// <summary>
    /// Rough token estimation (1 token ≈ 4 chars).
    /// </summary>
    private static int EstimateTokens(IReadOnlyList<ChatMessage> messages)
    {
        var totalChars = messages.Sum(m => m.Text.Length);
        return totalChars / 4;
    }

    /// <summary>
    /// Clears all history.
    /// </summary>
    public void Clear()
    {
        _originalHistory.Clear();
        _compressedHistory.Clear();
        _compressionSummary = null;
    }
}
