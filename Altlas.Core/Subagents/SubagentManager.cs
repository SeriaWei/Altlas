using System.Collections.Concurrent;
using Altlas.Core.Logging;

namespace Altlas.Core.Subagents;

/// <summary>
/// Manages background subagent tasks: queuing, concurrency limits, timeouts, cleanup,
/// and push-based notifications. Subagents run asynchronously without blocking the main
/// conversation. Completion, mid-run help requests, and live task creation are all
/// raised as events so front ends never have to poll.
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
    /// Raised synchronously when a task is created (before it starts running), so front
    /// ends can subscribe to the task's live event stream in time to catch every event.
    /// Handlers run on the caller's thread and must not block.
    /// </summary>
    public event Action<SubagentTask>? TaskStarted;

    /// <summary>
    /// Raised when a subagent task completes (successfully, failed, or cancelled).
    /// Handlers run on a worker thread; each is isolated so one failure cannot
    /// prevent the others from receiving the notification.
    /// </summary>
    public event Action<SubagentTask>? TaskCompleted;

    /// <summary>
    /// Raised when a running subagent asks the parent or user for help mid-run
    /// (its NotifyParent tool). Handlers run on a worker thread.
    /// </summary>
    public event Action<SubagentTask, string>? TaskNotified;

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
    /// <param name="resumeSourceId">
    /// Id of a finished task whose persisted session seeds this run (resume), or null
    /// for a fresh task.
    /// </param>
    /// <param name="modelOverride">
    /// Explicit model reference ("provider:model") for this run. Takes priority over
    /// the definition's model and the main session's model.
    /// </param>
    /// <returns>The unique task id.</returns>
    public string Start(
        SubagentDefinition definition,
        string taskDescription,
        string? resumeSourceId = null,
        string? modelOverride = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskDescription);

        PruneCompleted();

        var id = NextId();
        var task = new SubagentTask(id, definition, taskDescription, resumeSourceId, modelOverride);
        _tasks[id] = task;

        // Route the task's mid-run help requests through the manager so front ends
        // have a single subscription point.
        task.HelpRequested += message => NotifyTaskHelp(task, message);

        RaiseTaskStarted(task);

        var acquired = _slots.Wait(0);
        if (acquired)
            task.MarkRunning();
        else
            Log.Info("subagent", $"{id} ({definition.Name}) queued: all {_slots.CurrentCount + 1} slot(s) are busy");

        _ = RunTaskWithTrackingAsync(task, acquired);

        return id;
    }

    /// <summary>
    /// Continues a finished task with its full history plus new instructions. The new
    /// run reuses the source task's definition and its persisted session.
    /// </summary>
    /// <param name="sourceId">Id of the finished task to continue.</param>
    /// <param name="instructions">New instructions for the continued run.</param>
    /// <returns>The id of the new task.</returns>
    /// <exception cref="InvalidOperationException">
    /// The source task is unknown or has not finished yet.
    /// </exception>
    public string Resume(string sourceId, string instructions)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(instructions);

        if (!_tasks.TryGetValue(sourceId, out var source))
        {
            var message = $"Task '{sourceId}' is no longer tracked (it may have been pruned or the process restarted).";
            Log.Warning("subagent", message);
            throw new InvalidOperationException(message);
        }

        if (!source.IsTerminal)
        {
            var message = $"Task '{sourceId}' is still {source.State}; wait for it to finish before resuming.";
            Log.Warning("subagent", message);
            throw new InvalidOperationException(message);
        }

        Log.Info("subagent", $"Resuming task '{sourceId}'");

        return Start(
            source.Definition,
            instructions,
            resumeSourceId: sourceId,
            modelOverride: source.ModelOverride);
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
        if (_tasks.TryGetValue(id, out var task) && task.Cancel())
        {
            Log.Info("subagent", $"{id} ({task.Definition.Name}) cancellation requested in state {task.State}");
            return true;
        }

        Log.Debug("subagent", "Cancel {0} was a no-op (unknown or already finished)", id);
        return false;
    }

    /// <summary>
    /// Cancels all queued and running tasks. Returns the number of tasks that were cancelled.
    /// </summary>
    /// <returns>The number of tasks for which cancellation was requested.</returns>
    public int CancelAll()
    {
        int cancelled = 0;
        foreach (var task in _tasks.Values)
        {
            if (task.Cancel())
                cancelled++;
        }

        if (cancelled > 0)
            Log.Info("subagent", $"Cancelled {cancelled} subagent task(s)");

        return cancelled;
    }

    /// <summary>
    /// Sends a follow-up instruction to a running task. The message is delivered after the
    /// subagent's current turn finishes.
    /// </summary>
    /// <param name="id">The task id.</param>
    /// <param name="message">The instruction to deliver.</param>
    /// <returns>True when the message was queued.</returns>
    public bool SendMessage(string id, string message)
    {
        return _tasks.TryGetValue(id, out var task) && task.EnqueueSteering(message);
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

    private async Task RunTaskWithTrackingAsync(SubagentTask task, bool acquired)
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
                .RunAsync(task, linked.Token)
                .ConfigureAwait(false);

            // The real executor (AgentEngine) reports cancellation as a Cancelled outcome
            // instead of throwing, so a timeout must be detected from the timer here;
            // otherwise it would be indistinguishable from a user cancellation.
            var timedOut = timeoutCts?.IsCancellationRequested == true;

            if (task.Token.IsCancellationRequested)
            {
                Log.Info("subagent", $"{task.Id} was cancelled");
                task.MarkCancelled(result);
            }
            else if (result.Cancelled && timedOut)
            {
                Log.Warning("subagent",
                    $"{task.Id} ({task.Definition.Name}) timed out after {task.Definition.TimeoutSeconds}s");
                task.MarkFailed($"Timed out after {task.Definition.TimeoutSeconds}s.");
            }
            else if (result.Cancelled)
            {
                Log.Info("subagent", $"{task.Id} was cancelled during the run");
                task.MarkCancelled(result);
            }
            else
            {
                task.MarkCompleted(result);
            }
        }
        catch (OperationCanceledException) when (task.Token.IsCancellationRequested)
        {
            Log.Info("subagent", $"{task.Id} cancellation took effect before it started");
            task.MarkCancelled();
        }
        catch (OperationCanceledException) when (timeoutCts?.IsCancellationRequested == true)
        {
            Log.Warning("subagent",
                $"{task.Id} ({task.Definition.Name}) timed out after {task.Definition.TimeoutSeconds}s");
            task.MarkFailed($"Timed out after {task.Definition.TimeoutSeconds}s.");
        }
        catch (Exception ex)
        {
            // The run faulted rather than reporting a failure: the stack matters here.
            Log.Error("subagent", $"{task.Id} ({task.Definition.Name}) failed to run", ex);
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

    private void RaiseTaskStarted(SubagentTask task)
    {
        var handlers = TaskStarted;
        if (handlers is null)
            return;

        foreach (var handler in handlers.GetInvocationList().Cast<Action<SubagentTask>>())
        {
            try { handler(task); }
            catch
            {
                // A broken subscriber must not prevent the task from starting.
            }
        }
    }

    private void NotifyTaskHelp(SubagentTask task, string message)
    {
        var handlers = TaskNotified;
        if (handlers is null)
            return;

        foreach (var handler in handlers.GetInvocationList().Cast<Action<SubagentTask, string>>())
        {
            try { handler(task, message); }
            catch
            {
                // A broken subscriber must not break the subagent's run.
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

        LogShutdown("Subagent manager disposed");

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

        LogShutdown("Subagent manager disposed");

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

    /// <summary>Logs how many tracked tasks had not finished when shutdown started.</summary>
    private void LogShutdown(string kind)
    {
        var tasks = _tasks.Values.ToArray();
        if (tasks.Length == 0)
            return;

        var unfinished = tasks.Count(t => !t.IsTerminal);
        if (unfinished > 0)
            Log.Info("subagent", $"{kind}: {unfinished} of {tasks.Length} task(s) had not finished");
    }
}