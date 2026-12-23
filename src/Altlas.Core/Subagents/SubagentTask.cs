using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Altlas.Core.Subagents;

/// <summary>
/// State of a background subagent run.
/// </summary>
public enum SubagentState
{
    /// <summary>Queued but not yet started.</summary>
    Queued,

    /// <summary>Currently running.</summary>
    Running,

    /// <summary>Completed successfully.</summary>
    Completed,

    /// <summary>Failed with an error.</summary>
    Failed,

    /// <summary>Cancelled by user or system.</summary>
    Cancelled,
}

/// <summary>
/// A tracked background subagent run. Besides the state machine and final result, a task
/// is a live observation point: it emits <see cref="SubagentEvent"/>s as the subagent
/// works, keeps a display transcript, tracks its current activity and turn budget, and
/// carries a steering inbox so the parent agent or user can send follow-up instructions
/// that are delivered after the task's current turn finishes.
///
/// Mutable state is guarded by <c>_gate</c> so the worker thread and readers (UI, tools)
/// can access it safely. Events are always raised outside the lock: handlers may call
/// back into the task and must never deadlock against it.
/// </summary>
public sealed class SubagentTask
{
    /// <summary>Maximum follow-up messages held while the task runs.</summary>
    public const int MaxInboxMessages = 32;

    /// <summary>Maximum help requests (NotifyParent) a single task may raise.</summary>
    public const int MaxHelpRequests = 8;

    /// <summary>Display transcript is capped; the oldest entries are dropped first.</summary>
    public const int MaxTranscriptEntries = 2_000;

    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _stopwatch = new();
    private readonly TaskCompletionSource _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private readonly ConcurrentQueue<string> _inbox = new();
    private readonly List<TranscriptEvent> _transcript = new();
    private readonly StringBuilder _pendingThinking = new();
    private readonly StringBuilder _pendingAssistant = new();

    private SubagentState _state = SubagentState.Queued;
    private SubagentResult? _result;
    private string? _error;
    private string? _activity;
    private int _turnsUsed;
    private int _helpCount;
    private long _droppedTranscriptEntries;
    private bool _acceptingSteering = true;

    internal SubagentTask(
        string id,
        SubagentDefinition definition,
        string taskDescription,
        string? resumeSourceId = null,
        string? modelOverride = null)
    {
        Id = id;
        Definition = definition.Clone();
        TaskDescription = taskDescription;
        ResumeSourceId = resumeSourceId;
        ModelOverride = modelOverride;
        CreatedAt = DateTimeOffset.UtcNow;

        // Fresh tasks seed their transcript with the prompt. A resumed task is seeded by
        // the factory instead: the previous history must come first, then the new
        // instructions, so the transcript stays in chronological order.
        if (resumeSourceId is null)
            AppendTranscript(new TranscriptEvent(TranscriptEventKind.User, taskDescription));
    }

    /// <summary>Unique identifier for this task.</summary>
    public string Id { get; }

    /// <summary>The subagent definition snapshot used for this run.</summary>
    public SubagentDefinition Definition { get; }

    /// <summary>The task description.</summary>
    public string TaskDescription { get; }

    /// <summary>
    /// Id of the finished task whose persisted session seeds this run (resume),
    /// or null for a fresh task.
    /// </summary>
    public string? ResumeSourceId { get; }

    /// <summary>
    /// Model reference explicitly requested when this task was started
    /// (e.g. "openai:gpt-4o"). Takes priority over the definition's model and the
    /// main session's model; null or empty = inherit.
    /// </summary>
    public string? ModelOverride { get; }

    /// <summary>When the task was created (queued).</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>When the task actually started running, or null while queued.</summary>
    public DateTimeOffset? StartedAt { get; private set; }

    /// <summary>When the task reached a terminal state, or null while active.</summary>
    public DateTimeOffset? CompletedAt { get; private set; }

    /// <summary>Current state of the task.</summary>
    public SubagentState State
    {
        get { lock (_gate) return _state; }
    }

    /// <summary>Result when completed, null otherwise.</summary>
    public SubagentResult? Result
    {
        get { lock (_gate) return _result; }
    }

    /// <summary>Error message when failed, null otherwise.</summary>
    public string? Error
    {
        get { lock (_gate) return _error; }
    }

    /// <summary>
    /// What the subagent is doing right now (e.g. "running Bash", "responding"),
    /// or null when idle. Updated through the emit methods.
    /// </summary>
    public string? Activity
    {
        get { lock (_gate) return _activity; }
    }

    /// <summary>Model turns consumed so far across all steering turns.</summary>
    public int TurnsUsed
    {
        get { lock (_gate) return _turnsUsed; }
    }

    /// <summary>Follow-up messages queued but not yet delivered.</summary>
    public int QueuedSteeringCount => _inbox.Count;

    /// <summary>Elapsed running time; zero while still queued.</summary>
    public TimeSpan Elapsed => _stopwatch.Elapsed;

    /// <summary>True once the task can no longer change state.</summary>
    public bool IsTerminal => State is SubagentState.Completed or SubagentState.Failed or SubagentState.Cancelled;

    /// <summary>
    /// Live event stream: text, tool traffic, state changes, activity, queued steering.
    /// Raised on the worker thread.
    /// </summary>
    public event Action<SubagentEvent>? LiveEvent;

    /// <summary>
    /// Raised when the subagent asks the parent or user for help mid-run
    /// (its NotifyParent tool). The manager re-raises this as a notification.
    /// </summary>
    public event Action<string>? HelpRequested;

    /// <summary>
    /// Snapshot of the display transcript (task prompt, streamed answers, tool calls,
    /// steering messages, help requests). Newest last.
    /// </summary>
    public IReadOnlyList<TranscriptEvent> Transcript => TranscriptSnapshot.Entries;

    /// <summary>
    /// Atomic snapshot of the transcript plus the absolute index of its first entry.
    /// The display transcript is capped, so consumers that follow it incrementally
    /// (e.g. <c>/subagent tail</c>) must use <see cref="TranscriptSnapshotData.StartIndex"/>
    /// to notice when the oldest entries were dropped.
    /// </summary>
    public TranscriptSnapshotData TranscriptSnapshot
    {
        get { lock (_gate) return new TranscriptSnapshotData(_droppedTranscriptEntries, _transcript.ToList()); }
    }

    /// <summary>Completes when the run, including cleanup, has fully finished.</summary>
    internal Task Completion => _completion.Task;

    internal CancellationToken Token => _cts.Token;

    // ------------------------------------------------------------- live emission

    /// <summary>Records a chunk of the subagent's reasoning stream.</summary>
    public void EmitThinkingDelta(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        SubagentEvent? raised = null;
        lock (_gate)
        {
            if (IsTerminalState(_state))
                return;

            FlushAssistantLocked();
            _pendingThinking.Append(text);
            raised = SetActivityLocked("thinking")
                ? new SubagentEvent.ActivityChanged(_activity)
                : null;
        }

        RaiseLive(new SubagentEvent.ThinkingDelta(text));
        if (raised is not null)
            RaiseLive(raised);
    }

    /// <summary>Records a chunk of the subagent's answer stream.</summary>
    public void EmitTextDelta(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        SubagentEvent? activityChanged = null;
        lock (_gate)
        {
            if (IsTerminalState(_state))
                return;

            FlushThinkingLocked();
            _pendingAssistant.Append(text);
            activityChanged = SetActivityLocked("responding")
                ? new SubagentEvent.ActivityChanged(_activity)
                : null;
        }

        RaiseLive(new SubagentEvent.TextDelta(text));
        if (activityChanged is not null)
            RaiseLive(activityChanged);
    }

    /// <summary>Records a tool invocation started by the subagent.</summary>
    public void EmitToolCall(ToolCallInfo call)
    {
        ArgumentNullException.ThrowIfNull(call);

        SubagentEvent? activityChanged = null;
        lock (_gate)
        {
            if (IsTerminalState(_state))
                return;

            FlushPendingLocked();
            _transcript.Add(new TranscriptEvent(
                TranscriptEventKind.ToolCall, call.ArgumentSummary, ToolName: call.ToolName));
            activityChanged = SetActivityLocked($"running {call.ToolName}")
                ? new SubagentEvent.ActivityChanged(_activity)
                : null;
            TrimTranscriptLocked();
        }

        RaiseLive(new SubagentEvent.ToolCallStarted(call.ToolName, call.ArgumentSummary));
        if (activityChanged is not null)
            RaiseLive(activityChanged);
    }

    /// <summary>Records a finished tool invocation.</summary>
    public void EmitToolResult(ToolResultInfo result)
    {
        ArgumentNullException.ThrowIfNull(result);

        lock (_gate)
        {
            if (IsTerminalState(_state))
                return;

            _transcript.Add(new TranscriptEvent(
                TranscriptEventKind.ToolResult,
                result.Summary,
                ToolName: result.ToolName,
                Summary: result.Summary,
                ElapsedMilliseconds: (long)result.Elapsed.TotalMilliseconds,
                Outcome: result.Outcome));
            TrimTranscriptLocked();
        }

        RaiseLive(new SubagentEvent.ToolCallCompleted(
            result.ToolName, result.Summary, result.RawResult, result.Elapsed, result.Outcome));
    }

    /// <summary>
    /// Updates the current activity description and raises <see cref="SubagentEvent.ActivityChanged"/>
    /// when it differs from the previous value. Null clears it.
    /// </summary>
    public void EmitActivity(string? description)
    {
        SubagentEvent raised;
        lock (_gate)
        {
            if (IsTerminalState(_state))
                return;

            if (!SetActivityLocked(description))
                return;

            raised = new SubagentEvent.ActivityChanged(_activity);
        }

        RaiseLive(raised);
    }

    /// <summary>
    /// Flushes any buffered reasoning/answer text into the transcript. Called at turn
    /// boundaries and by observers (tail, UI polling) that want incremental output.
    /// </summary>
    public void FlushTranscript()
    {
        lock (_gate)
        {
            FlushPendingLocked();
            TrimTranscriptLocked();
        }
    }

    /// <summary>Records the total number of model turns consumed so far.</summary>
    internal void SetTurnsUsed(int turns)
    {
        lock (_gate)
        {
            _turnsUsed = turns;
        }
    }

    /// <summary>Appends a display transcript entry (used to seed resumed runs).</summary>
    public void AppendTranscript(TranscriptEvent entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        lock (_gate)
        {
            _transcript.Add(entry);
            TrimTranscriptLocked();
        }
    }

    // ------------------------------------------------------------------ steering

    /// <summary>
    /// Queues a follow-up instruction for delivery after the subagent's current turn.
    /// Returns false when the task is finished, no longer accepting steering, the message
    /// is empty, or the inbox is full.
    /// </summary>
    public bool EnqueueSteering(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;

        lock (_gate)
        {
            if (IsTerminalState(_state) || !_acceptingSteering)
                return false;

            if (_inbox.Count >= MaxInboxMessages)
                return false;

            _inbox.Enqueue(message);
            _transcript.Add(new TranscriptEvent(
                TranscriptEventKind.User, $"[follow-up] {message.Trim()}"));
            TrimTranscriptLocked();
        }

        RaiseLive(new SubagentEvent.SteeringQueued(message));
        return true;
    }

    /// <summary>
    /// Closes the steering inbox and returns any messages still queued. Once sealed, later
    /// <see cref="EnqueueSteering"/> calls fail, so a message can never be accepted after
    /// the runner has finished delivering and it cannot be lost silently.
    /// </summary>
    internal IReadOnlyList<string> SealSteering()
    {
        lock (_gate)
        {
            _acceptingSteering = false;

            var messages = new List<string>();
            while (_inbox.TryDequeue(out var message))
                messages.Add(message);

            return messages;
        }
    }

    /// <summary>Removes and returns all queued follow-up messages.</summary>
    public IReadOnlyList<string> DrainSteering()
    {
        var messages = new List<string>();
        while (_inbox.TryDequeue(out var message))
            messages.Add(message);

        return messages;
    }

    // ---------------------------------------------------------------------- help

    /// <summary>
    /// Records a mid-run help request from the subagent and raises
    /// <see cref="HelpRequested"/>. Returns false when the task is finished, the
    /// message is empty, or the per-task request limit is reached.
    /// </summary>
    public bool RequestHelp(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;

        lock (_gate)
        {
            if (IsTerminalState(_state))
                return false;

            if (_helpCount >= MaxHelpRequests)
                return false;

            _helpCount++;
            _transcript.Add(new TranscriptEvent(
                TranscriptEventKind.System, $"[help requested] {message.Trim()}"));
            TrimTranscriptLocked();
        }

        RaiseHelpRequested(message.Trim());
        return true;
    }

    // -------------------------------------------------------- state transitions

    internal void MarkRunning()
    {
        SubagentState previous;
        lock (_gate)
        {
            if (_state != SubagentState.Queued)
                return;

            previous = _state;
            _state = SubagentState.Running;
            StartedAt = DateTimeOffset.UtcNow;
        }

        _stopwatch.Start();
        RaiseLive(new SubagentEvent.StateChanged(previous, SubagentState.Running));
    }

    internal void MarkCompleted(SubagentResult result)
    {
        SubagentState previous;
        lock (_gate)
        {
            if (IsTerminalState(_state))
                return;

            previous = _state;
            _state = SubagentState.Completed;
            _result = result;
            CompletedAt = DateTimeOffset.UtcNow;
            _activity = null;
            _acceptingSteering = false;
            FlushPendingLocked();
            TrimTranscriptLocked();
        }

        _stopwatch.Stop();
        RaiseLive(new SubagentEvent.StateChanged(previous, SubagentState.Completed));
    }

    internal void MarkCancelled(SubagentResult? partial = null)
    {
        SubagentState previous;
        lock (_gate)
        {
            if (IsTerminalState(_state))
                return;

            previous = _state;
            _state = SubagentState.Cancelled;
            _result = partial;
            CompletedAt = DateTimeOffset.UtcNow;
            _activity = null;
            _acceptingSteering = false;
            FlushPendingLocked();
            TrimTranscriptLocked();
        }

        _stopwatch.Stop();
        RaiseLive(new SubagentEvent.StateChanged(previous, SubagentState.Cancelled));
    }

    internal void MarkFailed(string error)
    {
        SubagentState previous;
        lock (_gate)
        {
            if (IsTerminalState(_state))
                return;

            previous = _state;
            _state = SubagentState.Failed;
            _error = error;
            CompletedAt = DateTimeOffset.UtcNow;
            _activity = null;
            _acceptingSteering = false;
            FlushPendingLocked();
            TrimTranscriptLocked();
        }

        _stopwatch.Stop();
        RaiseLive(new SubagentEvent.StateChanged(previous, SubagentState.Failed));
    }

    /// <summary>
    /// Requests cancellation. Returns false when the task is already finished.
    /// </summary>
    public bool Cancel()
    {
        lock (_gate)
        {
            if (IsTerminalState(_state))
                return false;
        }

        try
        {
            _cts.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    internal void SignalCompletion() => _completion.TrySetResult();

    internal void DisposeCancellation() => _cts.Dispose();

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// Sets the activity description. Returns true when the value changed (the caller
    /// then raises <see cref="SubagentEvent.ActivityChanged"/>). Must be called under <c>_gate</c>.
    /// </summary>
    private bool SetActivityLocked(string? description)
    {
        if (_activity == description)
            return false;

        _activity = description;
        return true;
    }

    private void FlushThinkingLocked()
    {
        if (_pendingThinking.Length == 0)
            return;

        _transcript.Add(new TranscriptEvent(
            TranscriptEventKind.Thinking, _pendingThinking.ToString()));
        _pendingThinking.Clear();
    }

    private void FlushAssistantLocked()
    {
        if (_pendingAssistant.Length == 0)
            return;

        _transcript.Add(new TranscriptEvent(
            TranscriptEventKind.Assistant, _pendingAssistant.ToString()));
        _pendingAssistant.Clear();
    }

    private void FlushPendingLocked()
    {
        FlushThinkingLocked();
        FlushAssistantLocked();
    }

    private void TrimTranscriptLocked()
    {
        var excess = _transcript.Count - MaxTranscriptEntries;
        if (excess > 0)
        {
            _transcript.RemoveRange(0, excess);
            _droppedTranscriptEntries += excess;
        }
    }

    /// <summary>
    /// Raises a live event without letting a broken observer fault the subagent run.
    /// Handlers may call back into the task, so this must be called outside <c>_gate</c>.
    /// </summary>
    private void RaiseLive(SubagentEvent e)
    {
        var handlers = LiveEvent;
        if (handlers is null)
            return;

        foreach (var handler in handlers.GetInvocationList())
        {
            try { ((Action<SubagentEvent>)handler)(e); }
            catch
            {
                // Observers must never break the run they are watching.
            }
        }
    }

    private void RaiseHelpRequested(string message)
    {
        var handlers = HelpRequested;
        if (handlers is null)
            return;

        foreach (var handler in handlers.GetInvocationList())
        {
            try { ((Action<string>)handler)(message); }
            catch
            {
                // A broken notification subscriber must not break the run.
            }
        }
    }

    private static bool IsTerminalState(SubagentState state) =>
        state is SubagentState.Completed or SubagentState.Failed or SubagentState.Cancelled;
}

/// <summary>
/// A consistent view of a task's display transcript. <c>StartIndex</c> is the absolute
/// position of <c>Entries[0]</c>; it grows as the capped transcript drops its oldest
/// entries, letting incremental followers detect the shift.
/// </summary>
/// <param name="StartIndex">Absolute index of the first retained transcript entry.</param>
/// <param name="Entries">A copy of the retained transcript entries, newest last.</param>
public readonly record struct TranscriptSnapshotData(
    long StartIndex,
    IReadOnlyList<TranscriptEvent> Entries);