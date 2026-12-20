using System.Text;

namespace Altlas.Core;

/// <summary>Lifecycle of one todo item.</summary>
public enum TodoStatus
{
    /// <summary>Not started yet.</summary>
    Pending,

    /// <summary>Currently being worked on. At most one item holds this status.</summary>
    InProgress,

    /// <summary>Done.</summary>
    Completed,
}

/// <summary>One task in the session's todo list.</summary>
/// <param name="Id">Short identifier the model uses to update the item (assigned by the list).</param>
/// <param name="Content">What has to be done, in the imperative ("Fix the parser").</param>
/// <param name="Status">Where the task stands.</param>
/// <param name="ActiveForm">Optional present-continuous wording shown while the task is in progress.</param>
public sealed record TodoItem(string Id, string Content, TodoStatus Status, string? ActiveForm = null)
{
    public bool IsCompleted => Status == TodoStatus.Completed;

    public bool IsInProgress => Status == TodoStatus.InProgress;

    public bool IsPending => Status == TodoStatus.Pending;

    /// <summary>Wording to show while this item is the active one.</summary>
    public string Display => IsInProgress && !string.IsNullOrWhiteSpace(ActiveForm)
        ? ActiveForm!
        : Content;
}

/// <summary>An item to add: the text plus the optional in-progress wording.</summary>
/// <param name="Content">What has to be done.</param>
/// <param name="ActiveForm">Present-continuous wording, e.g. "Fixing the parser".</param>
public sealed record TodoInput(string Content, string? ActiveForm = null);

/// <summary>
/// Immutable view of the todo list at one instant. The UI renders from this, so it never
/// observes the list while it is being mutated.
/// </summary>
/// <param name="Items">Items in display order.</param>
public sealed record TodoSnapshot(IReadOnlyList<TodoItem> Items)
{
    /// <summary>An empty list.</summary>
    public static TodoSnapshot Empty { get; } = new(Array.Empty<TodoItem>());

    public int Total => Items.Count;

    public int Completed => Count(TodoStatus.Completed);

    public int InProgress => Count(TodoStatus.InProgress);

    public int Pending => Count(TodoStatus.Pending);

    public int Remaining => Total - Completed;

    public bool IsEmpty => Items.Count == 0;

    /// <summary>True when there is at least one item and all of them are done.</summary>
    public bool AllCompleted => Items.Count > 0 && Completed == Items.Count;

    /// <summary>
    /// The item the agent is working on now: the in-progress one, otherwise the first
    /// unfinished one. Null when everything is done or the list is empty.
    /// </summary>
    public TodoItem? Current =>
        Items.FirstOrDefault(item => item.IsInProgress)
        ?? Items.FirstOrDefault(item => !item.IsCompleted);

    /// <summary>Compact progress such as <c>2/5</c>.</summary>
    public string Progress => $"{Completed}/{Total}";

    private int Count(TodoStatus status) => Items.Count(item => item.Status == status);
}

/// <summary>The result of adding items: what was added, what was ignored and why.</summary>
/// <param name="Snapshot">List state after the change.</param>
/// <param name="Added">Items that were created, with their assigned ids.</param>
/// <param name="Skipped">Reasons the remaining inputs were not added.</param>
public sealed record TodoAddResult(
    TodoSnapshot Snapshot,
    IReadOnlyList<TodoItem> Added,
    IReadOnlyList<string> Skipped);

/// <summary>
/// The session's todo list: an ordered set of tasks the agent maintains while it works.
/// </summary>
/// <remarks>
/// Thread-safe: the model's tool calls run on the turn's thread while the UI reads the
/// snapshot from another one. Every mutation publishes an immutable
/// <see cref="TodoSnapshot"/> through <see cref="Changed"/> after the lock is released,
/// so handlers may call back into the list without deadlocking.
/// </remarks>
public sealed class TodoList
{
    /// <summary>Hard cap on the list length; a plan longer than this is not a plan.</summary>
    public const int MaxItems = 200;

    private readonly object _gate = new();
    private readonly List<TodoItem> _items = new();
    private int _nextId = 1;

    /// <summary>Raised after every mutation, with the new state.</summary>
    public event Action<TodoSnapshot>? Changed;

    /// <summary>Current state.</summary>
    public TodoSnapshot Snapshot
    {
        get
        {
            lock (_gate)
                return new TodoSnapshot(_items.ToArray());
        }
    }

    /// <summary>
    /// Replaces the whole list (session restore). Ids already present are kept; items
    /// without one get a fresh id.
    /// </summary>
    public TodoSnapshot Replace(IEnumerable<TodoItem>? items)
    {
        TodoSnapshot snapshot;

        lock (_gate)
        {
            _items.Clear();
            _nextId = 1;

            if (items is not null)
            {
                foreach (var item in items)
                {
                    if (item is null || string.IsNullOrWhiteSpace(item.Content))
                        continue;

                    var id = string.IsNullOrWhiteSpace(item.Id) ? NewIdLocked() : item.Id.Trim();
                    _items.Add(new TodoItem(id, item.Content.Trim(), item.Status, Normalize(item.ActiveForm)));

                    if (int.TryParse(id, out var numeric) && numeric >= _nextId)
                        _nextId = numeric + 1;
                }
            }

            snapshot = new TodoSnapshot(_items.ToArray());
        }

        Changed?.Invoke(snapshot);
        return snapshot;
    }

    /// <summary>
    /// Appends tasks. Blank and duplicate entries (same text, case-insensitive) are
    /// skipped and reported instead of failing the whole call.
    /// </summary>
    public TodoAddResult Add(IReadOnlyList<TodoInput> inputs)
    {
        var added = new List<TodoItem>();
        var skipped = new List<string>();
        TodoSnapshot snapshot;

        lock (_gate)
        {
            foreach (var input in inputs)
            {
                var content = input.Content?.Trim() ?? string.Empty;
                if (content.Length == 0)
                {
                    skipped.Add("an empty task was ignored");
                    continue;
                }

                if (_items.Any(item => string.Equals(item.Content, content, StringComparison.OrdinalIgnoreCase)))
                {
                    skipped.Add($"'{TodoDisplay.Preview(content)}' is already on the list");
                    continue;
                }

                if (_items.Count >= MaxItems)
                {
                    skipped.Add($"the list is full ({MaxItems} items)");
                    break;
                }

                var item = new TodoItem(NewIdLocked(), content, TodoStatus.Pending, Normalize(input.ActiveForm));
                _items.Add(item);
                added.Add(item);
            }

            snapshot = new TodoSnapshot(_items.ToArray());
        }

        if (added.Count > 0 || skipped.Count > 0)
            Changed?.Invoke(snapshot);

        return new TodoAddResult(snapshot, added, skipped);
    }

    /// <summary>
    /// Updates one item, resolved by id or by exact text. Setting an item in progress
    /// demotes any other in-progress item back to pending, so the list always names a
    /// single current task.
    /// </summary>
    /// <param name="idOrContent">Item id, or its exact text.</param>
    /// <param name="status">New status, or null to leave it unchanged.</param>
    /// <param name="content">New text, or null to leave it unchanged.</param>
    /// <param name="activeForm">New in-progress wording, or null to leave it unchanged.</param>
    /// <param name="updated">The item as it now stands.</param>
    /// <param name="error">Why the update could not be applied, when it returns false.</param>
    public bool TryUpdate(
        string idOrContent,
        TodoStatus? status,
        string? content,
        string? activeForm,
        out TodoItem updated,
        out string? error)
    {
        TodoSnapshot snapshot;

        lock (_gate)
        {
            updated = default!;

            if (!TryResolveLocked(idOrContent, out var index, out error))
                return false;

            var current = _items[index];
            var newContent = string.IsNullOrWhiteSpace(content) ? current.Content : content!.Trim();
            var newActive = activeForm is null ? current.ActiveForm : Normalize(activeForm);
            var newStatus = status ?? current.Status;

            // Only one item can be the current one.
            if (newStatus == TodoStatus.InProgress)
            {
                for (var i = 0; i < _items.Count; i++)
                {
                    if (i != index && _items[i].Status == TodoStatus.InProgress)
                        _items[i] = _items[i] with { Status = TodoStatus.Pending };
                }
            }

            updated = new TodoItem(current.Id, newContent, newStatus, newActive);
            _items[index] = updated;
            snapshot = new TodoSnapshot(_items.ToArray());
        }

        Changed?.Invoke(snapshot);
        error = null;
        return true;
    }

    /// <summary>Removes one item, resolved by id or exact text.</summary>
    public bool TryRemove(string idOrContent, out TodoItem removed, out string? error)
    {
        TodoSnapshot snapshot;

        lock (_gate)
        {
            removed = default!;

            if (!TryResolveLocked(idOrContent, out var index, out error))
                return false;

            removed = _items[index];
            _items.RemoveAt(index);
            snapshot = new TodoSnapshot(_items.ToArray());
        }

        Changed?.Invoke(snapshot);
        error = null;
        return true;
    }

    /// <summary>Empties the list.</summary>
    public TodoSnapshot Clear()
    {
        TodoSnapshot snapshot;

        lock (_gate)
        {
            _items.Clear();
            _nextId = 1;
            snapshot = TodoSnapshot.Empty;
        }

        Changed?.Invoke(snapshot);
        return snapshot;
    }

    private bool TryResolveLocked(string idOrContent, out int index, out string? error)
    {
        index = -1;
        error = null;

        var key = idOrContent?.Trim() ?? string.Empty;
        if (key.Length == 0)
        {
            error = "A todo id or the exact task text is required.";
            return false;
        }

        for (var i = 0; i < _items.Count; i++)
        {
            if (string.Equals(_items[i].Id, key, StringComparison.OrdinalIgnoreCase))
            {
                index = i;
                return true;
            }
        }

        var matches = new List<int>(1);
        for (var i = 0; i < _items.Count; i++)
        {
            if (string.Equals(_items[i].Content, key, StringComparison.OrdinalIgnoreCase))
                matches.Add(i);
        }

        if (matches.Count == 1)
        {
            index = matches[0];
            return true;
        }

        if (matches.Count > 1)
        {
            error = $"Several todos match '{TodoDisplay.Preview(key)}' ({string.Join(", ", matches.Select(i => _items[i].Id))}); use the id instead.";
            return false;
        }

        var available = _items.Count == 0
            ? "the list is empty"
            : "known ids: " + string.Join(", ", _items.Select(item => item.Id));

        error = $"No todo matches '{TodoDisplay.Preview(key)}' ({available}).";
        return false;
    }

    private string NewIdLocked() => (_nextId++).ToString();

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>
/// Shared text formatting for the todo list: the model-facing checklist, the compact
/// progress summary, and the status names used by the tools.
/// </summary>
public static class TodoDisplay
{
    /// <summary>Longest task preview kept on one line.</summary>
    private const int PreviewChars = 60;

    /// <summary>Marker of an item, ASCII so it reads the same in every transcript.</summary>
    public static string Glyph(TodoStatus status) => status switch
    {
        TodoStatus.Completed => "[x]",
        TodoStatus.InProgress => "[~]",
        _ => "[ ]",
    };

    /// <summary>Stable machine-facing status name.</summary>
    public static string StatusName(TodoStatus status) => status switch
    {
        TodoStatus.Completed => "completed",
        TodoStatus.InProgress => "in_progress",
        _ => "pending",
    };

    /// <summary>
    /// Parses a status the model may send: the canonical names plus the usual synonyms
    /// (<c>done</c>, <c>start</c>, <c>todo</c>, ...).
    /// </summary>
    public static bool TryParseStatus(string? text, out TodoStatus status)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "completed":
            case "complete":
            case "done":
            case "finished":
            case "closed":
            case "x":
                status = TodoStatus.Completed;
                return true;

            case "in_progress":
            case "in-progress":
            case "inprogress":
            case "progress":
            case "active":
            case "doing":
            case "started":
            case "start":
            case "working":
                status = TodoStatus.InProgress;
                return true;

            case "pending":
            case "todo":
            case "open":
            case "not_started":
            case "not-started":
            case "backlog":
            case "reset":
                status = TodoStatus.Pending;
                return true;

            default:
                status = TodoStatus.Pending;
                return false;
        }
    }

    /// <summary>One line for an item: <c>[x] 2. Write the tests</c>.</summary>
    public static string Line(TodoItem item) =>
        $"{Glyph(item.Status)} {item.Id}. {item.Content}";

    /// <summary>
    /// The model-facing checklist. Ids are included because the model needs them to
    /// update an item later.
    /// </summary>
    public static string Checklist(TodoSnapshot snapshot)
    {
        if (snapshot.IsEmpty)
            return "(no todos)";

        var sb = new StringBuilder();
        for (var i = 0; i < snapshot.Items.Count; i++)
        {
            if (i > 0)
                sb.Append('\n');

            sb.Append(Line(snapshot.Items[i]));
        }

        return sb.ToString();
    }

    /// <summary>Compact progress: <c>1/3 completed, 1 in progress, 1 pending</c>.</summary>
    public static string Summary(TodoSnapshot snapshot)
    {
        if (snapshot.IsEmpty)
            return "no todos";

        var parts = new List<string>(3) { $"{snapshot.Completed}/{snapshot.Total} completed" };

        if (snapshot.InProgress > 0)
            parts.Add($"{snapshot.InProgress} in progress");

        if (snapshot.Pending > 0)
            parts.Add($"{snapshot.Pending} pending");

        return string.Join(", ", parts);
    }

    /// <summary>
    /// One-line status for a prompt or status bar: the progress plus what is being
    /// worked on now. Null when there is nothing to show.
    /// </summary>
    public static string? Live(TodoSnapshot snapshot)
    {
        if (snapshot.IsEmpty)
            return null;

        var current = snapshot.Current;
        var progress = $"{snapshot.Progress}";

        if (snapshot.AllCompleted)
            return $"{progress} done";

        return current is null
            ? progress
            : $"{progress} · {Preview(current.Display)}";
    }

    /// <summary>Flattens and clips text so it stays on one display line.</summary>
    public static string Preview(string? text, int maxChars = PreviewChars) =>
        ToolDisplay.Preview(text, maxChars) ?? string.Empty;
}
