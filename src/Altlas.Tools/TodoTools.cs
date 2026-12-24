using System.ComponentModel;
using System.Text;
using Altlas.Core;

namespace Altlas.Tools;

/// <summary>
/// Base for the tools that edit the session's todo list. They all publish their result as
/// a checklist plus a one-line progress summary, so the model and the transcript agree on
/// what the plan looks like now.
/// </summary>
/// <remarks>
/// The list is resolved per call through a provider instead of being captured once: the
/// runtime swaps sessions (resume, /clear) and each session owns its own plan, so a
/// captured instance would keep editing the plan of a session that is no longer open.
/// </remarks>
public abstract class TodoToolBase : ToolBase
{
    private readonly Func<TodoList> _list;

    protected TodoToolBase(string name, string methodName, Func<TodoList> list)
        : base(name, methodName)
    {
        _list = list;
    }

    public override ToolCapabilities Capabilities { get; } = new() { IsTodoList = true };

    /// <summary>The todo list of the session that is open right now.</summary>
    protected TodoList List => _list();

    /// <summary>Text returned to the model: an optional note, then the checklist.</summary>
    protected static string Report(string? note, TodoSnapshot snapshot)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(note))
            sb.AppendLine(note.Trim());

        sb.AppendLine($"Todo list ({TodoDisplay.Summary(snapshot)}):");
        sb.Append(TodoDisplay.Checklist(snapshot));

        // Name the item to work on: the one already started, or the next one up.
        var current = snapshot.Current;
        if (!snapshot.IsEmpty && !snapshot.AllCompleted && current is not null)
        {
            var label = current.IsInProgress ? "In progress" : "Next";
            sb.Append('\n').Append($"{label}: {current.Id}. {current.Content}");
        }

        return sb.ToString();
    }

    /// <summary>One-line display summary; errors stay whole.</summary>
    protected static string Summarize(object? result)
    {
        var text = result?.ToString() ?? string.Empty;
        if (text.StartsWith("[ERROR]", StringComparison.Ordinal))
            return text;

        return text.Split('\n')[0].TrimEnd('\r');
    }

    /// <summary>
    /// <c>"3 items"</c> for an array argument, so the call line says how big the plan is
    /// instead of dumping the whole list.
    /// </summary>
    protected static string? ItemsPreview(ToolCallArguments args, string key)
    {
        var value = args.Find(key);
        if (value is not System.Text.Json.JsonElement element ||
            element.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            return null;
        }

        var count = element.GetArrayLength();
        return count == 0 ? "empty" : $"{count} item{(count == 1 ? string.Empty : "s")}";
    }
}

/// <summary>
/// Declares or replaces the whole todo list. This is the tool to reach for when a task
/// needs several steps: write the plan up front, keep exactly one item in progress, and
/// mark each item completed as soon as it is really done.
/// </summary>
public sealed class TodoWriteTool : TodoToolBase
{
    public TodoWriteTool(Func<TodoList> list)
        : base("TodoWrite", nameof(Write), list)
    {
    }

    [Description(
        "Create or replace the todo list for the work in progress. Send the complete list on every call: " +
        "items you leave out are removed, and items that are unchanged keep their id. Use it for multi-step " +
        "tasks so progress stays visible; keep exactly one item in_progress while you work on it and mark it " +
        "completed the moment it is done. Skip it for a single, trivial step.")]
    public string Write(
        [Description("The todo list, in the order it should be worked through.")]
        TodoWriteItem[] todos)
    {
        if (todos is null)
            return "[ERROR] 'todos' is required. Pass an empty array to clear the list.";

        // Content already on the list keeps its id, so ids the model has seen stay valid.
        var existing = List.Snapshot.Items
            .GroupBy(item => item.Content, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Id, StringComparer.OrdinalIgnoreCase);

        var items = new List<TodoItem>(todos.Length);
        var skipped = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inProgress = 0;

        foreach (var todo in todos)
        {
            var content = todo?.Content?.Trim() ?? string.Empty;
            if (content.Length == 0)
            {
                skipped.Add("an empty task was ignored");
                continue;
            }

            if (!seen.Add(content))
            {
                skipped.Add($"'{TodoDisplay.Preview(content)}' was listed twice; the second one was ignored");
                continue;
            }

            // No status is the normal case: a fresh plan is all pending.
            var status = TodoStatus.Pending;
            if (!string.IsNullOrWhiteSpace(todo!.Status) && !TodoDisplay.TryParseStatus(todo.Status, out status))
            {
                status = TodoStatus.Pending;
                skipped.Add(
                    $"unknown status '{ToolDisplay.Preview(todo.Status, 20)}' for '{TodoDisplay.Preview(content)}'; " +
                    "used pending (valid: pending, in_progress, completed)");
            }

            // A plan names one current task; extra in-progress entries become pending.
            if (status == TodoStatus.InProgress)
            {
                inProgress++;
                if (inProgress > 1)
                {
                    status = TodoStatus.Pending;
                    skipped.Add($"'{TodoDisplay.Preview(content)}' was not the first in_progress item; used pending");
                }
            }

            var id = existing.TryGetValue(content, out var knownId) ? knownId : string.Empty;
            items.Add(new TodoItem(id, content, status, todo.ActiveForm));
        }

        var snapshot = List.Replace(items);

        if (snapshot.IsEmpty && skipped.Count == 0)
            return "Todo list cleared; there are no todos.";

        var note = skipped.Count == 0
            ? null
            : "Note: " + string.Join("; ", skipped) + ".";

        return Report(note, snapshot);
    }

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args) =>
        ItemsPreview(args, "todos") ?? ToolDisplay.Generic(args);

    /// <inheritdoc/>
    public override string FormatResult(object? result) => Summarize(result);
}

/// <summary>Model-facing input for one item of <see cref="TodoWriteTool"/>.</summary>
public sealed class TodoWriteItem
{
    /// <summary>The task, phrased in the imperative.</summary>
    [Description("The task, in the imperative (e.g. 'Add the parser test').")]
    public string Content { get; set; } = string.Empty;

    /// <summary>Where the task stands.</summary>
    [Description("One of pending, in_progress, completed. Default: pending.")]
    public string? Status { get; set; }

    /// <summary>Wording shown while the task is the current one.</summary>
    [Description("Optional present-continuous wording shown while the task runs (e.g. 'Adding the parser test').")]
    public string? ActiveForm { get; set; }
}

/// <summary>Appends tasks without touching the ones already on the list.</summary>
public sealed class TodoAddTool : TodoToolBase
{
    public TodoAddTool(Func<TodoList> list)
        : base("TodoAdd", nameof(Add), list)
    {
    }

    [Description(
        "Append one or more tasks to the todo list without touching the existing items. Use it when new work " +
        "turns up mid-task; use TodoWrite to re-plan the whole list instead. Tasks that are already on the " +
        "list are ignored. Returns the assigned ids.")]
    public string Add(
        [Description("Tasks to append, in order.")]
        TodoAddItem[] todos)
    {
        if (todos is null || todos.Length == 0)
            return "[ERROR] At least one task is required.";

        var result = List.Add(todos
            .Where(todo => todo is not null)
            .Select(todo => new TodoInput(todo.Content ?? string.Empty, todo.ActiveForm))
            .ToList());

        if (result.Added.Count == 0)
        {
            var reason = result.Skipped.Count == 0
                ? "nothing was added"
                : string.Join("; ", result.Skipped);
            return $"[ERROR] No todo was added: {reason}.";
        }

        var ids = string.Join(", ", result.Added.Select(item => $"{item.Id} ({TodoDisplay.Preview(item.Content, 40)})"));
        var note = $"Added {result.Added.Count} todo{(result.Added.Count == 1 ? string.Empty : "s")}: {ids}.";
        if (result.Skipped.Count > 0)
            note += " Ignored: " + string.Join("; ", result.Skipped) + ".";

        return Report(note, result.Snapshot);
    }

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args) =>
        ItemsPreview(args, "todos") ?? ToolDisplay.Generic(args);

    /// <inheritdoc/>
    public override string FormatResult(object? result) => Summarize(result);
}

/// <summary>Model-facing input for one item of <see cref="TodoAddTool"/>.</summary>
public sealed class TodoAddItem
{
    /// <summary>The task, phrased in the imperative.</summary>
    [Description("The task, in the imperative (e.g. 'Write the migration test').")]
    public string Content { get; set; } = string.Empty;

    /// <summary>Wording shown while the task is the current one.</summary>
    [Description("Optional present-continuous wording shown while the task runs (e.g. 'Writing the migration test').")]
    public string? ActiveForm { get; set; }
}

/// <summary>Marks a task started or done, or rewrites its text.</summary>
public sealed class TodoUpdateTool : TodoToolBase
{
    public TodoUpdateTool(Func<TodoList> list)
        : base("TodoUpdate", nameof(Update), list)
    {
    }

    [Description(
        "Update one todo: mark it in_progress when you start it, completed when it is done, pending to put it " +
        "back in the queue, and/or rewrite its text. Only one todo can be in_progress; marking one demotes the " +
        "previous one to pending. Identify the item by its id or by its exact text.")]
    public string Update(
        [Description("Todo id from the list (e.g. '3'), or the exact task text.")]
        string todo,
        [Description("New status: pending, in_progress, or completed. Omit to leave it unchanged.")]
        string? status = null,
        [Description("Replacement task text. Omit to leave it unchanged.")]
        string? content = null,
        [Description("Replacement present-continuous wording for the in-progress line. Omit to leave it unchanged.")]
        string? activeForm = null)
    {
        TodoStatus? parsedStatus = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!TodoDisplay.TryParseStatus(status, out var value))
                return $"[ERROR] Unknown status '{ToolDisplay.Preview(status, 20)}'. Use pending, in_progress, or completed.";

            parsedStatus = value;
        }

        if (parsedStatus is null && string.IsNullOrWhiteSpace(content) && activeForm is null)
            return "[ERROR] Nothing to change: pass a status, content, or activeForm.";

        if (!List.TryUpdate(todo, parsedStatus, content, activeForm, out var updated, out var error))
            return $"[ERROR] {error}";

        var snapshot = List.Snapshot;
        var change = parsedStatus switch
        {
            TodoStatus.Completed => $"marked {updated.Id} completed",
            TodoStatus.InProgress => $"{updated.Id} is now in progress",
            TodoStatus.Pending => $"{updated.Id} is back in the queue",
            _ => $"updated {updated.Id}",
        };

        if (content is { Length: > 0 })
            change += $" (text: {TodoDisplay.Preview(updated.Content, 40)})";

        var note = $"{char.ToUpperInvariant(change[0])}{change[1..]}.";

        if (snapshot.AllCompleted)
            note += " Every todo is completed.";

        return Report(note, snapshot);
    }

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args)
    {
        var subject = args.ShortText("todo", 40);
        var status = args.Raw("status");

        if (subject is null)
            return ToolDisplay.Generic(args);

        return status is null ? subject : $"{subject} → {status.ToLowerInvariant()}";
    }

    /// <inheritdoc/>
    public override string FormatResult(object? result) => Summarize(result);
}

/// <summary>Reports the current list, so the agent can see what is still open.</summary>
public sealed class TodoListTool : TodoToolBase
{
    public TodoListTool(Func<TodoList> list)
        : base("TodoList", nameof(ListTodos), list)
    {
    }

    [Description(
        "Show the todo list: every item with its id, status and text, plus what is in progress and what is " +
        "still open. Use it when you need to check what is left to do.")]
    public string ListTodos()
    {
        var snapshot = List.Snapshot;

        if (snapshot.IsEmpty)
            return "The todo list is empty. Use TodoWrite to plan the work.";

        var sb = new StringBuilder();
        sb.AppendLine(Report(null, snapshot));
        sb.AppendLine();

        if (snapshot.AllCompleted)
        {
            sb.Append("All todos are completed.");
        }
        else
        {
            sb.Append($"Still open ({snapshot.Remaining}): ")
              .Append(string.Join(", ", snapshot.Items
                  .Where(item => !item.IsCompleted)
                  .Select(item => $"{item.Id}. {TodoDisplay.Preview(item.Content, 40)}")));
        }

        return sb.ToString();
    }

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args) => string.Empty;

    /// <inheritdoc/>
    public override string FormatResult(object? result) => Summarize(result);
}

/// <summary>Drops one task from the list.</summary>
public sealed class TodoRemoveTool : TodoToolBase
{
    public TodoRemoveTool(Func<TodoList> list)
        : base("TodoRemove", nameof(Remove), list)
    {
    }

    [Description(
        "Remove one todo from the list by its id or its exact text, for work that is no longer needed. " +
        "Use TodoClear to drop the whole list.")]
    public string Remove(
        [Description("Todo id from the list (e.g. '2'), or the exact task text.")]
        string todo)
    {
        if (!List.TryRemove(todo, out var removed, out var error))
            return $"[ERROR] {error}";

        return Report($"Removed {removed.Id} ({TodoDisplay.Preview(removed.Content, 40)}).", List.Snapshot);
    }

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args) =>
        args.ShortText("todo", 40) ?? ToolDisplay.Generic(args);

    /// <inheritdoc/>
    public override string FormatResult(object? result) => Summarize(result);
}

/// <summary>Empties the list when the plan is no longer relevant.</summary>
public sealed class TodoClearTool : TodoToolBase
{
    public TodoClearTool(Func<TodoList> list)
        : base("TodoClear", nameof(Clear), list)
    {
    }

    [Description(
        "Remove every todo from the list. Use it when the plan was abandoned or the work moved somewhere else; " +
        "marking items completed is the right way to finish a plan.")]
    public string Clear()
    {
        var before = List.Snapshot.Total;
        List.Clear();

        return before == 0
            ? "The todo list was already empty."
            : $"Todo list cleared; {before} item{(before == 1 ? string.Empty : "s")} removed.";
    }

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args) => string.Empty;

    /// <inheritdoc/>
    public override string FormatResult(object? result) => Summarize(result);
}
