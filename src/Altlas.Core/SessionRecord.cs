using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// One line in a session JSONL file. A single shape covers headers, messages, the compaction
/// checkpoint, the plan, and display transcript events; <see cref="Kind"/> says which.
/// </summary>
internal sealed record SessionEntry(
    int Index,
    string? Role,
    string? Text,
    DateTime Timestamp,
    string? Kind = null,
    string? Type = null,
    string? ToolName = null,
    string? Summary = null,
    long? ElapsedMs = null,
    string? Outcome = null,
    string? CallId = null,
    List<ContentEntry>? Contents = null,
    int? ThroughIndex = null,
    int? CompressionCount = null,
    string? BaseWorkspace = null,
    string? CurrentDirectory = null,
    List<SessionTodo>? Todos = null,
    int? Version = null);

/// <summary>One rich content part inside a stored message.</summary>
internal sealed record ContentEntry(
    string Type,
    string? Text = null,
    string? CallId = null,
    string? Name = null,
    Dictionary<string, object?>? Arguments = null,
    string? Result = null);

/// <summary>
/// Converts between the in-memory session model and the on-disk JSONL records: builds one
/// entry per message / checkpoint / plan / transcript event, and rebuilds them on load.
/// Keeping this here leaves <see cref="SessionStore"/> to own only file layout and I/O.
/// </summary>
internal static class SessionRecord
{
    /// <summary>Serializer settings shared by every read and write of a session file.</summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public static SessionEntry HeaderEntry(DateTime now, string? baseWorkspace, string? currentDirectory) =>
        new(0, null, null, now,
            Kind: "session",
            BaseWorkspace: baseWorkspace,
            CurrentDirectory: currentDirectory,
            Version: 1);

    public static SessionEntry MessageEntry(ChatMessage message, int index, DateTime now) =>
        new(index,
            message.Role.Value,
            SessionManager.Describe(message),
            now,
            Kind: "message",
            Contents: BuildContents(message));

    public static SessionEntry CompactionEntry(string summary, int through, int count, DateTime now) =>
        new(0, null, null, now,
            Kind: "compaction",
            Summary: summary,
            ThroughIndex: through,
            CompressionCount: count);

    public static SessionEntry TodosEntry(List<SessionTodo> todos, DateTime now) =>
        new(0, null, null, now, Kind: "todos", Todos: todos);

    public static SessionEntry EventEntry(TranscriptEvent ev, DateTime now) =>
        new(0,
            null,
            ev.Text,
            now,
            Kind: "event",
            Type: EventTypeName(ev.Kind),
            ToolName: ev.ToolName,
            Summary: ev.Summary,
            ElapsedMs: ev.ElapsedMilliseconds,
            Outcome: ev.Outcome.ToString(),
            CallId: ev.CallId);

    public static List<SessionTodo> ToStoredTodos(IReadOnlyList<TodoItem> items) =>
        items
            .Select(item => new SessionTodo(
                item.Id,
                item.Content,
                TodoDisplay.StatusName(item.Status),
                item.ActiveForm))
            .ToList();

    public static string TodosKeyOf(List<SessionTodo> todos) =>
        JsonSerializer.Serialize(todos, Options);

    public static string CompactionKeyOf(string summary, int through, int count) =>
        $"{through}|{count}|{summary}";

    /// <summary>Rebuilds the chat message stored in an entry, preferring rich contents.</summary>
    public static ChatMessage Rebuild(SessionEntry entry)
    {
        var role = entry.Role switch
        {
            "user" => ChatRole.User,
            "assistant" => ChatRole.Assistant,
            "tool" => ChatRole.Tool,
            "system" => ChatRole.System,
            _ => ChatRole.User,
        };

        if (entry.Contents is { Count: > 0 })
        {
            var contents = new List<AIContent>(entry.Contents.Count);

            foreach (var content in entry.Contents)
            {
                switch (content.Type)
                {
                    case "text" when !string.IsNullOrEmpty(content.Text):
                        contents.Add(new TextContent(content.Text));
                        break;

                    case "call":
                        contents.Add(new FunctionCallContent(
                            content.CallId ?? string.Empty,
                            content.Name ?? string.Empty,
                            content.Arguments));
                        break;

                    case "result":
                        contents.Add(new FunctionResultContent(
                            content.CallId ?? string.Empty,
                            content.Result ?? string.Empty));
                        break;
                }
            }

            if (contents.Count > 0)
                return new ChatMessage(role, contents);
        }

        // Old sessions only stored flattened text; keeping this path makes them loadable.
        return new ChatMessage(role, entry.Text ?? string.Empty);
    }

    private static List<ContentEntry>? BuildContents(ChatMessage message)
    {
        if (message.Contents.Count == 0)
            return null;

        var contents = new List<ContentEntry>(message.Contents.Count);

        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case TextContent text when !string.IsNullOrEmpty(text.Text):
                    contents.Add(new ContentEntry("text", Text: text.Text));
                    break;

                case FunctionCallContent call:
                    contents.Add(new ContentEntry(
                        "call",
                        CallId: call.CallId,
                        Name: call.Name,
                        Arguments: call.Arguments is null
                            ? null
                            : new Dictionary<string, object?>(call.Arguments)));
                    break;

                case FunctionResultContent result:
                    contents.Add(new ContentEntry(
                        "result",
                        CallId: result.CallId,
                        Result: result.Result?.ToString()));
                    break;
            }
        }

        return contents.Count == 0 ? null : contents;
    }

    /// <summary>
    /// Rebuilds the todo list from its stored form. An item whose status cannot be read
    /// is restored as pending rather than dropped: losing the text would be worse.
    /// </summary>
    public static List<TodoItem> RebuildTodos(List<SessionTodo>? todos)
    {
        var items = new List<TodoItem>(todos?.Count ?? 0);
        if (todos is null)
            return items;

        foreach (var todo in todos)
        {
            if (todo is null || string.IsNullOrWhiteSpace(todo.Content))
                continue;

            if (!TodoDisplay.TryParseStatus(todo.Status, out var status))
                status = TodoStatus.Pending;

            items.Add(new TodoItem(todo.Id ?? string.Empty, todo.Content, status, todo.ActiveForm));
        }

        return items;
    }

    public static TranscriptEvent RebuildEvent(SessionEntry entry)
    {
        var kind = entry.Type?.ToLowerInvariant() switch
        {
            "assistant" => TranscriptEventKind.Assistant,
            "thinking" => TranscriptEventKind.Thinking,
            "tool_call" => TranscriptEventKind.ToolCall,
            "tool_result" => TranscriptEventKind.ToolResult,
            "system" => TranscriptEventKind.System,
            _ => TranscriptEventKind.User,
        };

        var outcome = Enum.TryParse<ToolOutcome>(entry.Outcome, ignoreCase: true, out var parsed)
            ? parsed
            : ToolOutcome.Success;

        return new TranscriptEvent(
            kind,
            entry.Text ?? string.Empty,
            entry.ToolName,
            entry.Summary,
            entry.ElapsedMs ?? 0,
            outcome,
            entry.CallId);
    }

    private static string EventTypeName(TranscriptEventKind kind) => kind switch
    {
        TranscriptEventKind.Assistant => "assistant",
        TranscriptEventKind.Thinking => "thinking",
        TranscriptEventKind.ToolCall => "tool_call",
        TranscriptEventKind.ToolResult => "tool_result",
        TranscriptEventKind.System => "system",
        _ => "user",
    };
}
