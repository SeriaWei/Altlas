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
/// A tracked background subagent run. Mutable state is guarded so the worker thread
/// and readers (UI, tools) can access it safely.
/// </summary>
public sealed class SubagentTask
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _stopwatch = new();
    private readonly TaskCompletionSource _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();

    private SubagentState _state = SubagentState.Queued;
    private SubagentResult? _result;
    private string? _error;

    internal SubagentTask(string id, SubagentDefinition definition, string taskDescription)
    {
        Id = id;
        Definition = definition.Clone();
        TaskDescription = taskDescription;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Unique identifier for this task.</summary>
    public string Id { get; }

    /// <summary>The subagent definition snapshot used for this run.</summary>
    public SubagentDefinition Definition { get; }

    /// <summary>The task description.</summary>
    public string TaskDescription { get; }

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

    /// <summary>Elapsed running time; zero while still queued.</summary>
    public TimeSpan Elapsed => _stopwatch.Elapsed;

    /// <summary>Completes when the run, including cleanup, has fully finished.</summary>
    internal Task Completion => _completion.Task;

    /// <summary>True once the task can no longer change state.</summary>
    public bool IsTerminal => State is SubagentState.Completed or SubagentState.Failed or SubagentState.Cancelled;

    internal CancellationToken Token => _cts.Token;

    internal void MarkRunning()
    {
        lock (_gate)
        {
            if (_state != SubagentState.Queued)
                return;

            _state = SubagentState.Running;
            StartedAt = DateTimeOffset.UtcNow;
        }

        _stopwatch.Start();
    }

    internal void MarkCompleted(SubagentResult result)
    {
        lock (_gate)
        {
            if (IsTerminalState(_state)) return;
            _state = SubagentState.Completed;
            _result = result;
            CompletedAt = DateTimeOffset.UtcNow;
        }

        _stopwatch.Stop();
    }

    internal void MarkCancelled(SubagentResult? partial = null)
    {
        lock (_gate)
        {
            if (IsTerminalState(_state)) return;
            _state = SubagentState.Cancelled;
            _result = partial;
            CompletedAt = DateTimeOffset.UtcNow;
        }

        _stopwatch.Stop();
    }

    internal void MarkFailed(string error)
    {
        lock (_gate)
        {
            if (IsTerminalState(_state)) return;
            _state = SubagentState.Failed;
            _error = error;
            CompletedAt = DateTimeOffset.UtcNow;
        }

        _stopwatch.Stop();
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

    private static bool IsTerminalState(SubagentState state) =>
        state is SubagentState.Completed or SubagentState.Failed or SubagentState.Cancelled;
}

/// <summary>
/// Manages background subagent tasks: queuing, concurrency limits, timeouts, cleanup,
/// and push-based completion notifications. Subagents run asynchronously without
/// blocking the main conversation.
/// </summary>
public sealed class SubagentManager : IDisposable, IAsyncDisposable
{
    /// <summary>Default maximum number of subagents running at the same time.</summary>
    public const int DefaultMaxConcurrent = 4;

    /// <summary>Default number of finished tasks kept for listing.</summary>
    public const int DefaultMaxRetainedCompleted = 50;

    /// <summary>Default time finished tasks stay available before being pruned.</summary>
    public static readonly TimeSpan DefaultCompletedRetention = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, SubagentTask> _tasks = new();
    private readonly SubagentRunner _runner;
    private readonly SemaphoreSlim _slots;
    private readonly int _maxRetainedCompleted;
    private readonly TimeSpan _completedRetention;
    private int _sequence;
    private bool _disposed;

    /// <summary>
    /// Raised when a subagent task completes (successfully, failed, or cancelled).
    /// Handlers run on a worker thread; each is isolated so one failure cannot
    /// prevent the others from receiving the notification.
    /// </summary>
    public event Action<SubagentTask>? TaskCompleted;

    /// <summary>
    /// Creates a manager with the given runner.
    /// </summary>
    /// <param name="runner">The runner that executes subagent tasks.</param>
    /// <param name="maxConcurrent">Maximum number of tasks running at once.</param>
    /// <param name="maxRetainedCompleted">Number of finished tasks kept for listing.</param>
    /// <param name="completedRetention">How long finished tasks stay available.</param>
    public SubagentManager(
        SubagentRunner runner,
        int maxConcurrent = DefaultMaxConcurrent,
        int maxRetainedCompleted = DefaultMaxRetainedCompleted,
        TimeSpan? completedRetention = null)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        if (maxConcurrent <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxConcurrent));
        if (maxRetainedCompleted < 0)
            throw new ArgumentOutOfRangeException(nameof(maxRetainedCompleted));

        _slots = new SemaphoreSlim(maxConcurrent, maxConcurrent);
        _maxRetainedCompleted = maxRetainedCompleted;
        _completedRetention = completedRetention ?? DefaultCompletedRetention;
    }

    /// <summary>
    /// Starts a subagent task in the background. Returns immediately with the task id.
    /// The task runs immediately when a concurrency slot is free, otherwise it stays
    /// <see cref="SubagentState.Queued"/> until a slot opens.
    /// </summary>
    /// <param name="definition">The subagent definition.</param>
    /// <param name="taskDescription">The task for the subagent to complete.</param>
    /// <returns>The unique task id.</returns>
    public string Start(SubagentDefinition definition, string taskDescription)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskDescription);

        PruneCompleted();

        var id = NextId();
        var task = new SubagentTask(id, definition, taskDescription);
        _tasks[id] = task;

        var acquired = _slots.Wait(0);
        if (acquired)
            task.MarkRunning();

        _ = RunTaskWithTrackingAsync(id, task, acquired);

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
            .OrderByDescending(t => t.CreatedAt)
            .ToList();
    }

    /// <summary>
    /// Cancels a queued or running task.
    /// </summary>
    /// <param name="id">The task id.</param>
    /// <returns>True if the task was found and cancellation was requested.</returns>
    public bool Cancel(string id)
    {
        return _tasks.TryGetValue(id, out var task) && task.Cancel();
    }

    /// <summary>
    /// Removes a finished task from tracking.
    /// </summary>
    /// <param name="id">The task id.</param>
    /// <returns>True if the task was removed.</returns>
    public bool Remove(string id)
    {
        if (!_tasks.TryGetValue(id, out var task) || !task.IsTerminal)
            return false;

        if (!_tasks.TryRemove(id, out var removed))
            return false;

        removed.DisposeCancellation();
        return true;
    }

    private async Task RunTaskWithTrackingAsync(string id, SubagentTask task, bool acquired)
    {
        // Yield so Start can return before a fast executor completes the task.
        await Task.Yield();

        CancellationTokenSource? timeoutCts = null;

        try
        {
            if (!acquired)
            {
                await _slots.WaitAsync(task.Token).ConfigureAwait(false);
                acquired = true;
            }

            if (task.Token.IsCancellationRequested)
            {
                task.MarkCancelled();
                return;
            }

            task.MarkRunning();

            var timeoutSeconds = task.Definition.TimeoutSeconds;
            if (timeoutSeconds > 0)
                timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));

            using var linked = timeoutCts is null
                ? CancellationTokenSource.CreateLinkedTokenSource(task.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(task.Token, timeoutCts.Token);

            var result = await _runner
                .RunAsync(task.Definition, task.TaskDescription, linked.Token)
                .ConfigureAwait(false);

            if (result.Cancelled || task.Token.IsCancellationRequested)
                task.MarkCancelled(result);
            else
                task.MarkCompleted(result);
        }
        catch (OperationCanceledException) when (task.Token.IsCancellationRequested)
        {
            task.MarkCancelled();
        }
        catch (OperationCanceledException) when (timeoutCts?.IsCancellationRequested == true)
        {
            task.MarkFailed($"Timed out after {task.Definition.TimeoutSeconds}s.");
        }
        catch (Exception ex)
        {
            task.MarkFailed(ex.Message);
        }
        finally
        {
            timeoutCts?.Dispose();

            if (acquired)
            {
                try { _slots.Release(); }
                catch (ObjectDisposedException) { /* shutting down */ }
            }

            task.SignalCompletion();
            PruneCompleted();
        }

        NotifyCompleted(task);
    }

    /// <summary>
    /// Drops finished tasks beyond the retention limit or older than the retention
    /// window. Running and queued tasks are never touched.
    /// </summary>
    private void PruneCompleted()
    {
        var cutoff = DateTimeOffset.UtcNow - _completedRetention;
        var finished = _tasks.Values
            .Where(t => t.IsTerminal)
            .OrderByDescending(t => t.CreatedAt)
            .ToList();

        for (var i = 0; i < finished.Count; i++)
        {
            var keep = i < _maxRetainedCompleted
                       && finished[i].CompletedAt is { } completed
                       && completed >= cutoff;

            if (keep)
                continue;

            if (_tasks.TryRemove(finished[i].Id, out var removed))
                removed.DisposeCancellation();
        }
    }

    private void NotifyCompleted(SubagentTask task)
    {
        var handlers = TaskCompleted;
        if (handlers is null)
            return;

        foreach (var handler in handlers.GetInvocationList().Cast<Action<SubagentTask>>())
        {
            try { handler(task); }
            catch
            {
                // A broken subscriber must not suppress other notifications or fault
                // the background tracking task.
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

        var tasks = _tasks.Values.ToArray();
        foreach (var task in tasks)
            task.Cancel();

        try
        {
            Task.WaitAll(tasks.Select(t => t.Completion).ToArray(), TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // Tracking tasks never fault, but shutdown should stay best-effort.
        }

        var allFinished = tasks.All(t => t.Completion.IsCompleted);
        foreach (var task in tasks.Where(t => t.Completion.IsCompleted))
            task.DisposeCancellation();

        _tasks.Clear();

        if (allFinished)
            _slots.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        var tasks = _tasks.Values.ToArray();
        foreach (var task in tasks)
            task.Cancel();

        try
        {
            await Task.WhenAll(tasks.Select(t => t.Completion))
                .WaitAsync(TimeSpan.FromSeconds(10))
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Leave handles to the GC rather than risk racing a still-running task.
        }

        var allFinished = tasks.All(t => t.Completion.IsCompleted);
        foreach (var task in tasks.Where(t => t.Completion.IsCompleted))
            task.DisposeCancellation();

        _tasks.Clear();

        if (allFinished)
            _slots.Dispose();
    }
}
