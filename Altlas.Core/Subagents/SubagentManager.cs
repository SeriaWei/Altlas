using System.Collections.Concurrent;
using System.Diagnostics;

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
/// A tracked background subagent run.
/// </summary>
public sealed class SubagentTask
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _stopwatch = new();

    internal SubagentTask(string id, SubagentDefinition definition, string taskDescription)
    {
        Id = id;
        Definition = definition;
        TaskDescription = taskDescription;
        StartedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Unique identifier for this task.</summary>
    public string Id { get; }

    /// <summary>The subagent definition used.</summary>
    public SubagentDefinition Definition { get; }

    /// <summary>The task description.</summary>
    public string TaskDescription { get; }

    /// <summary>When the task was started.</summary>
    public DateTimeOffset StartedAt { get; }

    /// <summary>Current state of the task.</summary>
    public SubagentState State { get; private set; } = SubagentState.Queued;

    /// <summary>Result when completed, null otherwise.</summary>
    public SubagentResult? Result { get; private set; }

    /// <summary>Error message when failed, null otherwise.</summary>
    public string? Error { get; private set; }

    /// <summary>Cancellation token source for this task.</summary>
    public CancellationTokenSource CancellationTokenSource => _cts;

    /// <summary>Elapsed time since start.</summary>
    public TimeSpan Elapsed => _stopwatch.Elapsed;

    internal void MarkRunning()
    {
        State = SubagentState.Running;
        _stopwatch.Start();
    }

    internal void MarkCompleted(SubagentResult result)
    {
        State = SubagentState.Completed;
        Result = result;
        _stopwatch.Stop();
    }

    internal void MarkFailed(string error)
    {
        State = SubagentState.Failed;
        Error = error;
        _stopwatch.Stop();
    }

    internal void MarkCancelled()
    {
        State = SubagentState.Cancelled;
        _stopwatch.Stop();
    }

    /// <summary>Requests cancellation of this task.</summary>
    public void Cancel() => _cts.Cancel();
}

/// <summary>
/// Manages background subagent tasks: starting, tracking, and retrieving results.
/// Subagents run asynchronously without blocking the main conversation.
/// </summary>
public sealed class SubagentManager : IDisposable
{
    private readonly ConcurrentDictionary<string, SubagentTask> _tasks = new();
    private readonly SubagentRunner _runner;
    private int _sequence;
    private bool _disposed;

    /// <summary>
    /// Raised when a subagent task completes (successfully, failed, or cancelled).
    /// </summary>
    public event Action<SubagentTask>? TaskCompleted;


    /// <summary>
    /// Raised when a task finishes while the main agent is idle: the result is injected
    /// into the main session and <see cref="NotifyMainAgent"/> runs a follow-up turn so the
    /// main agent can act on it without polling. Null while a turn is in flight (the caller
    /// queues the notification instead), so completions are never injected mid-turn.
    /// </summary>
    public Func<SubagentTask, Task>? NotifyMainAgent { get; set; }

    /// <summary>
    /// Creates a manager with the given runner.
    /// </summary>
    /// <param name="runner">The runner that executes subagent tasks.</param>
    public SubagentManager(SubagentRunner runner)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
    }

    /// <summary>
    /// Starts a subagent task in the background. Returns immediately with the task id.
    /// </summary>
    /// <param name="definition">The subagent definition.</param>
    /// <param name="taskDescription">The task for the subagent to complete.</param>
    /// <returns>The unique task id.</returns>
    public string Start(SubagentDefinition definition, string taskDescription)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskDescription);

        var id = NextId();

        // Create the task up front so Get/List can report it while it runs.
        var task = new SubagentTask(id, definition, taskDescription);
        _tasks[id] = task;
        task.MarkRunning();

        // Start the actual work in background
        _ = RunTaskWithTrackingAsync(id, task, task.CancellationTokenSource.Token);

        return id;
    }

    /// <summary>
    /// Gets the current state and result of a task.
    /// </summary>
    /// <param name="id">The task id.</param>
    /// <returns>The task, or null if not found.</returns>
    public SubagentTask? Get(string id)
    {
        return _tasks.TryGetValue(id, out var task) ? task : null;
    }

    /// <summary>
    /// Lists all tasks, newest first.
    /// </summary>
    public IReadOnlyList<SubagentTask> List()
    {
        return _tasks.Values
            .OrderByDescending(t => t.StartedAt)
            .ToList();
    }

    /// <summary>
    /// Cancels a running task.
    /// </summary>
    /// <param name="id">The task id.</param>
    /// <returns>True if the task was found and cancellation was requested.</returns>
    public bool Cancel(string id)
    {
        if (_tasks.TryGetValue(id, out var task))
        {
            task.Cancel();
            return true;
        }
        return false;
    }

    /// <summary>
    /// Removes a completed task from tracking.
    /// </summary>
    /// <param name="id">The task id.</param>
    /// <returns>True if the task was removed.</returns>
    public bool Remove(string id)
    {
        if (_tasks.TryGetValue(id, out var task) && task.State is SubagentState.Completed or SubagentState.Failed or SubagentState.Cancelled)
        {
            return _tasks.TryRemove(id, out _);
        }
        return false;
    }

    private async Task RunTaskWithTrackingAsync(
        string id,
        SubagentTask task,
        CancellationToken ct)
    {
        try
        {
            var result = await _runner.RunAsync(task.Definition, task.TaskDescription, ct);
            task.MarkCompleted(result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            task.MarkCancelled();
        }
        catch (Exception ex)
        {
            task.MarkFailed(ex.Message);
        }

        // Notify listeners: the REPL surfaces the completion, and when the main agent is
        // idle the result is injected into its session and a follow-up turn runs, so the
        // main agent never has to poll GetSubagentResult.
        TaskCompleted?.Invoke(task);

        var notify = NotifyMainAgent;
        if (notify is not null)
        {
            try
            {
                await notify(task);
            }
            catch
            {
                // A failed notification must not tear down the tracking task; the REPL's
                // queued-notification fallback still delivers the result.
            }
        }
    }

    private string NextId()
    {
        var id = Interlocked.Increment(ref _sequence);
        return $"sub_{id:D4}";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var task in _tasks.Values)
        {
            task.Cancel();
            task.CancellationTokenSource.Dispose();
        }
        _tasks.Clear();
    }
}