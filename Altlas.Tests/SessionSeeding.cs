using Altlas.Core;
using Microsoft.Extensions.AI;

namespace Altlas.Tests;

/// <summary>
/// Seeding helpers that put a conversation into a <see cref="SessionManager"/> without
/// running an agent.
///
/// Production code never writes history this way: the engine hands the new message to the
/// agent framework and <see cref="SessionChatHistoryProvider"/> stores what the run
/// produced. Tests that only need a pre-existing history (compaction, persistence, token
/// estimates) use these to build one directly.
/// </summary>
internal static class SessionSeeding
{
    /// <summary>Records the prompt in the transcript and in both histories.</summary>
    public static void AddUserMessage(this SessionManager session, string content)
    {
        session.BeginTurn(content);
        session.AppendHistory([new ChatMessage(ChatRole.User, content)]);
    }

    /// <summary>Adds an assistant message. Empty responses are ignored, as before.</summary>
    public static void AddAssistantMessage(this SessionManager session, string content)
    {
        if (!string.IsNullOrEmpty(content))
            session.AppendHistory([new ChatMessage(ChatRole.Assistant, content)]);
    }

    /// <summary>Adds an assistant message that only contains tool calls.</summary>
    public static void AddToolCalls(
        this SessionManager session,
        IReadOnlyList<FunctionCallContent> calls,
        IReadOnlyList<string> callIds)
    {
        var contents = new List<AIContent>(calls.Count);
        for (var i = 0; i < calls.Count; i++)
        {
            var id = i < callIds.Count ? callIds[i] : calls[i].CallId;
            contents.Add(new FunctionCallContent(id, calls[i].Name, calls[i].Arguments));
        }

        if (contents.Count > 0)
            session.AppendHistory([new ChatMessage(ChatRole.Assistant, contents)]);
    }

    /// <summary>Adds a tool message answering the calls in order.</summary>
    public static void AddToolResults(
        this SessionManager session,
        IReadOnlyList<string> rawResults,
        IReadOnlyList<string> callIds)
    {
        var contents = new List<AIContent>(rawResults.Count);
        for (var i = 0; i < rawResults.Count; i++)
        {
            var id = i < callIds.Count ? callIds[i] : $"call_{i}";
            contents.Add(new FunctionResultContent(id, rawResults[i]));
        }

        if (contents.Count > 0)
            session.AppendHistory([new ChatMessage(ChatRole.Tool, contents)]);
    }

    /// <summary>Adds a flattened tool result (legacy shape used by display code).</summary>
    public static void AddToolMessage(this SessionManager session, string toolName, string result)
        => session.AppendHistory([new ChatMessage(ChatRole.Tool, $"[Tool: {toolName}]\n{result}")]);
}
