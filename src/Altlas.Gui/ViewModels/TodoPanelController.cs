using System.Collections.ObjectModel;
using Altlas.Core;
using Altlas.Gui.Models;
using Altlas.Gui.Services;
using Avalonia.Threading;

namespace Altlas.Gui.ViewModels;

/// <summary>The status-bar projections of a plan snapshot.</summary>
public sealed record TodoPanelSummary(
    int Count,
    string Summary,
    string Current,
    int Percent,
    bool AllCompleted,
    bool IsEmpty);

/// <summary>
/// Owns the plan panel: the bound rows, the subscription to the current session's todo list,
/// in-place row updates, and the user's edit commands. <see cref="MainViewModel"/> keeps the
/// bound property names and forwards to this controller, so the XAML stays unchanged.
/// </summary>
public sealed class TodoPanelController
{
    private readonly ChatItemCollection _items;
    private readonly Func<AgentSessionService?> _service;
    private readonly Action<TodoPanelSummary> _onSummary;
    private readonly Action _saveSession;

    private TodoList? _list;

    public TodoPanelController(
        ChatItemCollection items,
        Func<AgentSessionService?> service,
        Action<TodoPanelSummary> onSummary,
        Action saveSession)
    {
        _items = items;
        _service = service;
        _onSummary = onSummary;
        _saveSession = saveSession;
    }

    /// <summary>Plan rows, bound directly by the view.</summary>
    public ObservableCollection<TodoRow> Rows { get; } = new();

    /// <summary>The plan of the session that is open now.</summary>
    public TodoSnapshot Snapshot => _list?.Snapshot ?? TodoSnapshot.Empty;

    /// <summary>
    /// Points the panel at the current session's list and renders it once. Called at startup
    /// and again whenever the session is replaced (/clear, resume), because each session owns
    /// its own plan.
    /// </summary>
    public void Bind()
    {
        var list = _service()?.Todos;

        if (!ReferenceEquals(list, _list))
        {
            if (_list is not null)
                _list.Changed -= OnChanged;

            _list = list;

            if (_list is not null)
                _list.Changed += OnChanged;
        }

        Render(Snapshot);
    }

    /// <summary>
    /// A todo tool (or the user, through /todo) changed the plan. The event may fire on the
    /// turn's thread, so it is marshalled like every other stream callback.
    /// </summary>
    private void OnChanged(TodoSnapshot snapshot) => OnUi(() => Render(snapshot));

    /// <summary>Rebuilds the plan panel and its status-bar summary from a snapshot.</summary>
    public void Render(TodoSnapshot snapshot)
    {
        var sameShape = Rows.Count == snapshot.Items.Count;
        if (sameShape)
        {
            for (var i = 0; i < snapshot.Items.Count; i++)
            {
                if (!string.Equals(Rows[i].Id, snapshot.Items[i].Id, StringComparison.Ordinal))
                {
                    sameShape = false;
                    break;
                }
            }
        }

        // A status flip is the common case; updating in place keeps the panel from
        // flickering (and losing scroll position) on every change.
        if (sameShape)
        {
            for (var i = 0; i < snapshot.Items.Count; i++)
                Rows[i].Update(snapshot.Items[i]);
        }
        else
        {
            Rows.Clear();
            foreach (var item in snapshot.Items)
                Rows.Add(new TodoRow(item));
        }

        _onSummary(new TodoPanelSummary(
            Count: snapshot.Total,
            Summary: TodoDisplay.Summary(snapshot),
            Current: snapshot.IsEmpty || snapshot.AllCompleted
                ? string.Empty
                : snapshot.Current is { } current
                    ? $"Next: {current.Display}"
                    : string.Empty,
            Percent: snapshot.Total == 0
                ? 0
                : (int)Math.Round(100.0 * snapshot.Completed / snapshot.Total),
            AllCompleted: snapshot.AllCompleted,
            IsEmpty: snapshot.IsEmpty));
    }

    /// <summary>
    /// Flips a row's completed state. The change goes through the session's list, so the
    /// next turn's model sees it, and it is persisted with the session like any other edit.
    /// </summary>
    public void Toggle(TodoRow? row)
    {
        if (_service() is null || row is null)
            return;

        var status = row.IsCompleted ? TodoStatus.Pending : TodoStatus.Completed;
        if (!_list!.TryUpdate(row.Id, status, content: null, activeForm: null, out _, out var error))
        {
            _items.Add(new SystemMessageItem(error ?? "The todo could not be updated.", SystemNoticeKind.Error));
            return;
        }

        _saveSession();
    }

    /// <summary>Marks a row as the task being worked on (or back to pending).</summary>
    public void Start(TodoRow? row)
    {
        if (_service() is null || row is null)
            return;

        var status = row.IsInProgress ? TodoStatus.Pending : TodoStatus.InProgress;
        if (!_list!.TryUpdate(row.Id, status, content: null, activeForm: null, out _, out var error))
        {
            _items.Add(new SystemMessageItem(error ?? "The todo could not be updated.", SystemNoticeKind.Error));
            return;
        }

        _saveSession();
    }

    /// <summary>Drops a row from the plan.</summary>
    public void Remove(TodoRow? row)
    {
        if (_service() is null || row is null)
            return;

        if (!_list!.TryRemove(row.Id, out _, out var error))
        {
            _items.Add(new SystemMessageItem(error ?? "The todo could not be removed.", SystemNoticeKind.Error));
            return;
        }

        _saveSession();
    }

    /// <summary>Empties the plan.</summary>
    public void Clear()
    {
        if (_service() is null || Snapshot.IsEmpty)
            return;

        var before = Snapshot.Total;
        _list!.Clear();
        _items.Add(new SystemMessageItem($"Cleared {before} todo(s).", SystemNoticeKind.Info));
        _saveSession();
    }

    private static void OnUi(Action a)
    {
        if (Dispatcher.UIThread.CheckAccess()) a();
        else Dispatcher.UIThread.Post(a);
    }

    public void Dispose()
    {
        if (_list is not null)
            _list.Changed -= OnChanged;
        _list = null;
    }
}
