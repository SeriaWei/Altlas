using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Altlas.Core;
using Altlas.Core.Subagents;
using Altlas.Gui.Models;
using Altlas.Gui.Services;
using Altlas.Host;
using Avalonia.Threading;

namespace Altlas.Gui.ViewModels;

/// <summary>
/// Owns the subagent sidebar: the live rows, their event subscriptions, reconciliation with
/// the manager's task list, and delivery of completed results / help requests back into the
/// main conversation. <see cref="MainViewModel"/> keeps the bound <see cref="Rows"/> collection
/// and forwards its commands here, so this state never bloats the view model.
/// </summary>
public sealed class SubagentPanelController : IDisposable
{
    private const int MaxRows = 20;

    private readonly ChatItemCollection _items;
    private readonly Func<AgentSessionService?> _service;
    private readonly Func<bool> _isBusy;
    private readonly Action _changed;
    private readonly ConcurrentQueue<PendingDelivery> _pending = new();

    // Touched only on the UI thread.
    private readonly Dictionary<string, SubagentRow> _rows = new();
    private readonly Dictionary<string, Action<SubagentEvent>> _liveHandlers = new();

    private AgentSessionService? _attached;
    private bool _delivering;
    private bool _disposed;

    /// <summary>A queued delivery: a finished task's result or a running task's help request.</summary>
    private readonly record struct PendingDelivery(SubagentTask Task, bool IsHelp, string? HelpMessage);

    public SubagentPanelController(
        ChatItemCollection items,
        Func<AgentSessionService?> service,
        Func<bool> isBusy,
        Action changed)
    {
        _items = items;
        _service = service;
        _isBusy = isBusy;
        _changed = changed;
    }

    /// <summary>Sidebar rows, newest first. Bound directly by the view.</summary>
    public ObservableCollection<SubagentRow> Rows { get; } = new();

    /// <summary>Subscribes to the service's task lifecycle events.</summary>
    public void Attach(AgentSessionService service)
    {
        Detach();
        _attached = service;
        service.SubagentStarted += OnStarted;
        service.SubagentCompleted += OnCompleted;
        service.SubagentNotified += OnNotified;
    }

    private void Detach()
    {
        if (_attached is null)
            return;

        _attached.SubagentStarted -= OnStarted;
        _attached.SubagentCompleted -= OnCompleted;
        _attached.SubagentNotified -= OnNotified;
        _attached = null;
    }

    /// <summary>Initialises then expands/collapses a row, rebuilding its transcript when opened.</summary>
    public void Toggle(SubagentRow? row)
    {
        if (row is null) return;
        row.IsExpanded = !row.IsExpanded;
        if (row.IsExpanded)
            row.RebuildLines();
    }

    /// <summary>Cancels a running task.</summary>
    public void Cancel(string? id)
    {
        if (id is null) return;
        _service()?.CancelSubagent(id);
        _changed();
    }

    /// <summary>
    /// Sends the row's input as a follow-up instruction while the task runs, or as resume
    /// instructions once it has finished (continuing from its persisted history).
    /// </summary>
    public void Submit(SubagentRow? row)
    {
        var service = _service();
        if (service is null || row is null) return;

        var text = row.SendInput.Trim();
        if (text.Length == 0) return;

        if (row.IsTerminal)
        {
            try
            {
                var newId = service.ResumeSubagent(row.Id, text);
                _items.Add(new SystemMessageItem(
                    $"Resumed {row.Id} as {newId}; continuing with its history.", SystemNoticeKind.Success));
            }
            catch (InvalidOperationException ex)
            {
                _items.Add(new SystemMessageItem(ex.Message, SystemNoticeKind.Error));
            }
        }
        else if (service.SendMessageToSubagent(row.Id, text))
        {
            _items.Add(new SystemMessageItem(
                $"Sent to {row.Id}; delivered after its current turn.", SystemNoticeKind.Info));
        }
        else
        {
            _items.Add(new SystemMessageItem(
                $"Could not send to {row.Id} (inbox full or task finished).", SystemNoticeKind.Warning));
        }

        row.SendInput = string.Empty;
        _changed();
    }

    /// <summary>
    /// Reconciles the sidebar rows with the tracked tasks: update live fields, drop rows
    /// whose task was pruned, and add any task that has no row yet (e.g. one created
    /// before the window opened).
    /// </summary>
    public void Refresh(IReadOnlyList<SubagentTask> tasks)
    {
        if (_disposed) return;

        var tracked = new HashSet<string>(tasks.Select(t => t.Id));

        // Drop rows for tasks the manager no longer tracks.
        foreach (var id in _rows.Keys.ToList())
        {
            if (tracked.Contains(id))
                continue;

            if (_rows.TryGetValue(id, out var stale))
                Rows.Remove(stale);
            _rows.Remove(id);
            UnsubscribeLive(id);
        }

        // Update existing rows; add rows for tasks that appeared without a start event.
        foreach (var t in tasks.Take(MaxRows))
        {
            if (_rows.TryGetValue(t.Id, out var row))
            {
                row.UpdateLive();
                if (row.IsExpanded)
                    row.RebuildLines();
            }
            else
            {
                var fresh = new SubagentRow(t);
                _rows[t.Id] = fresh;

                // A task discovered here may already be finished (e.g. it completed
                // before this timer tick). Its terminal event will never fire, so
                // subscribing would leak the handler until the row is trimmed.
                if (!t.IsTerminal)
                    SubscribeLive(t);

                Rows.Insert(0, fresh);
            }
        }

        Trim();
    }

    /// <summary>
    /// Injects completed subagent results into the main conversation and runs a turn so
    /// the model can act on them. Deferred while another turn is active; the view model
    /// calls it again once a turn finishes. All calls happen on the UI thread.
    /// </summary>
    public async Task DeliverPendingAsync()
    {
        var service = _service();
        if (service is null || _delivering || _isBusy() || service.IsTurnActive)
            return;

        if (_pending.IsEmpty)
            return;

        _delivering = true;

        try
        {
            var delivered = new List<PendingDelivery>();
            while (_pending.TryDequeue(out var item))
                delivered.Add(item);

            if (delivered.Count == 0)
                return;

            var completions = delivered.Where(d => !d.IsHelp).Select(d => d.Task).ToList();
            var helps = delivered.Where(d => d.IsHelp).ToList();

            var sb = new System.Text.StringBuilder();
            if (completions.Count > 0)
                sb.Append(SubagentNotifications.BuildMessage(completions));

            if (helps.Count > 0)
            {
                if (sb.Length > 0)
                    sb.Append("\n\n");

                sb.Append(string.Join("\n\n", helps.Select(h =>
                    SubagentNotifications.BuildHelpMessage(h.Task, h.HelpMessage!))));
            }

            await service.RunTurnAsync(sb.ToString(), isNotification: true);
        }
        catch (Exception ex)
        {
            _items.Add(new SystemMessageItem(
                $"Could not deliver subagent result: {ex.GetType().Name}: {ex.Message}",
                SystemNoticeKind.Error));
        }
        finally
        {
            _delivering = false;

            // More results may have arrived while the delivery turn was running.
            if (!_pending.IsEmpty && !_isBusy() && _service()?.IsTurnActive == false)
                _ = DeliverPendingAsync();
        }
    }

    private void OnCompleted(SubagentTask task) => OnUi(() =>
    {
        // Show the same one-line status the CLI prints; the result itself is delivered
        // to the model, and its reply is what the user sees next.
        _items.Add(new SystemMessageItem(
            SubagentNotifications.FormatCompletionLine(task),
            task.State == SubagentState.Completed
                ? SystemNoticeKind.Success
                : task.State == SubagentState.Failed
                    ? SystemNoticeKind.Error
                    : SystemNoticeKind.Warning));

        _pending.Enqueue(new PendingDelivery(task, IsHelp: false, null));
        _changed();
        _ = DeliverPendingAsync();
    });

    /// <summary>
    /// A task was created: add its live sidebar row and subscribe to its event stream so
    /// state, activity, and transcript update while it runs.
    /// </summary>
    private void OnStarted(SubagentTask task) => OnUi(() =>
    {
        if (_rows.ContainsKey(task.Id))
            return;

        var row = new SubagentRow(task);
        _rows[task.Id] = row;
        SubscribeLive(task);
        Rows.Insert(0, row);
        Trim();
        _changed();
    });

    /// <summary>
    /// A running subagent asked for help (NotifyParent). Surface it to the user and queue
    /// it for delivery to the model so the main agent can reply via MessageSubagent.
    /// </summary>
    private void OnNotified(SubagentTask task, string message) => OnUi(() =>
    {
        _items.Add(new SystemMessageItem(
            SubagentNotifications.FormatHelpLine(task, message),
            SystemNoticeKind.Warning));

        _pending.Enqueue(new PendingDelivery(task, IsHelp: true, message));
        _ = DeliverPendingAsync();
    });

    /// <summary>Wires a task's live events into its sidebar row.</summary>
    private void SubscribeLive(SubagentTask task)
    {
        void Handler(SubagentEvent e) => OnUi(() => OnLiveEvent(task, e));
        _liveHandlers[task.Id] = Handler;
        task.LiveEvent += Handler;
    }

    private void UnsubscribeLive(string id)
    {
        if (!_liveHandlers.TryGetValue(id, out var handler))
            return;

        if (_rows.TryGetValue(id, out var row))
            row.Task.LiveEvent -= handler;
        _liveHandlers.Remove(id);
    }

    /// <summary>
    /// Applies one live event to the row: refresh the header fields, rebuild the expanded
    /// transcript on discrete events, and release the subscription once the task ends.
    /// </summary>
    private void OnLiveEvent(SubagentTask task, SubagentEvent e)
    {
        if (!_rows.TryGetValue(task.Id, out var row))
            return;

        row.UpdateLive();

        if (row.IsExpanded && e is SubagentEvent.ToolCallStarted
            or SubagentEvent.ToolCallCompleted
            or SubagentEvent.StateChanged
            or SubagentEvent.SteeringQueued)
        {
            row.RebuildLines();
        }

        if (task.IsTerminal)
        {
            row.RebuildLines();
            UnsubscribeLive(task.Id);
        }
    }

    /// <summary>Keeps at most <see cref="MaxRows"/> rows; the oldest (last) are removed and unsubscribed.</summary>
    private void Trim()
    {
        while (Rows.Count > MaxRows)
        {
            var last = Rows[Rows.Count - 1];
            Rows.RemoveAt(Rows.Count - 1);
            _rows.Remove(last.Id);
            UnsubscribeLive(last.Id);
        }
    }

    private static void OnUi(Action a)
    {
        if (Dispatcher.UIThread.CheckAccess()) a();
        else Dispatcher.UIThread.Post(a);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Detach();

        foreach (var id in _liveHandlers.Keys.ToList())
            UnsubscribeLive(id);

        _rows.Clear();
        Rows.Clear();
    }
}
