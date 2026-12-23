using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Core.Subagents;
using Altlas.Host;

namespace Altlas.Gui.Services;

/// <summary>
/// The GUI's single entry point to the agent engine. Wraps <see cref="AgentRuntime"/> and
/// republishes its push-based callbacks (streaming text, thinking, tool traffic, compression,
/// background subagents) as .NET events. All events may fire on worker threads; the subscribing
/// ViewModel is responsible for marshalling to the UI thread.
/// </summary>
public sealed class AgentSessionService : IToolObserver, IDisposable
{
    private readonly AgentRuntime _runtime;
    private CancellationTokenSource? _turnCts;
    private volatile bool _turnActive;
    private bool _disposed;

    public AgentSessionService(AgentRuntime runtime)
    {
        _runtime = runtime;

        // Register as the tool observer so ToolGuard routes OnCall/OnResult to our events.
        // (AgentSessionService implements IToolObserver; the runtime's constructor takes
        //  the observer, but we're constructed from the runtime itself, so we register after.)
        _runtime.Guard.AddObserver(this);

        _runtime.SetCallbacks(
            onThinking: chunk => ThinkingChunk?.Invoke(chunk),
            onText: chunk => TextChunk?.Invoke(chunk),
            onCompression: report => Compressed?.Invoke(report),
            onEmptyResponseRetry: info => EmptyResponseRetry?.Invoke(info));
        _runtime.Subagents.TaskCompleted += OnSubagentCompleted;
        _runtime.Subagents.TaskStarted += OnSubagentStarted;
        _runtime.Subagents.TaskNotified += OnSubagentNotified;
    }

    // Named handlers, not lambdas: Dispose must be able to unsubscribe them.
    private void OnSubagentCompleted(SubagentTask task) => SubagentCompleted?.Invoke(task);
    private void OnSubagentStarted(SubagentTask task) => SubagentStarted?.Invoke(task);
    private void OnSubagentNotified(SubagentTask task, string message) => SubagentNotified?.Invoke(task, message);

    // --- events (may fire on worker threads) ---
    public event Action<string>? ThinkingChunk;
    public event Action<string>? TextChunk;
    public event Action<ToolCallInfo>? ToolCall;
    public event Action<ToolResultInfo>? ToolResult;
    public event Action<CompressionReport>? Compressed;
    public event Action<EmptyResponseRetryInfo>? EmptyResponseRetry;
    public event Action<SubagentTask>? SubagentCompleted;
    public event Action<SubagentTask>? SubagentStarted;
    public event Action<SubagentTask, string>? SubagentNotified;
    public event Action? TurnStarted;
    public event Action<TurnResult>? TurnEnded;

    /// <summary>True while a turn is running (drives the send/stop button).</summary>
    public bool IsTurnActive => _turnActive;

    // --- engine passthroughs ---
    public AgentRuntime Runtime => _runtime;
    public string ModelRef => _runtime.ModelRef;
    public string ModelDisplayName => _runtime.Model.DisplayName;
    public string? ThinkingEffort => _runtime.ThinkingEffort;
    public string WorkingDirectory => _runtime.WorkingDirectory;
    public string BaseWorkspace => _runtime.BaseWorkspace;

    /// <summary>Switches the directory tools operate in; sessions still save under the base.</summary>
    public bool TrySwitchWorkingDirectory(string path, out string? error)
        => _runtime.TrySwitchWorkingDirectory(path, out error);

    /// <summary>Error from the last config-file write, or null when it succeeded.</summary>
    public string? LastConfigWriteError => _runtime.LastConfigWriteError;

    public IReadOnlyList<ITool> Tools => (IReadOnlyList<ITool>)_runtime.Tools;
    public IReadOnlyList<string> ModelRefs => _runtime.Config.GetAllModelRefs().ToList();

    /// <summary>
    /// Runs one agent turn. Safe to await; raises TurnStarted/TurnEnded and streams.
    /// When <paramref name="isNotification"/> is true the input is injected as a marked
    /// background notification instead of a plain user message.
    /// </summary>
    public async Task RunTurnAsync(
        string input,
        CancellationToken externalCt = default,
        bool isNotification = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _turnCts?.Dispose();
        _turnCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        _turnActive = true;
        if (!isNotification)
            _runtime.Snapshots.BeginTurn();
        TurnStarted?.Invoke();

        try
        {
            var result = isNotification
                ? await _runtime.Engine.RunNotificationAsync(input, _turnCts.Token)
                : await _runtime.Engine.RunTurnAsync(input, _turnCts.Token);
            TurnEnded?.Invoke(result);
        }
        catch (OperationCanceledException)
        {
            TurnEnded?.Invoke(new TurnResult(string.Empty, 0, TimeSpan.Zero,
                _runtime.Session.EstimatedTokens, Cancelled: true));
        }
        catch (Exception ex)
        {
            TurnEnded?.Invoke(new TurnResult(
                $"[{ex.GetType().Name}] {ex.Message}", 0, TimeSpan.Zero,
                _runtime.Session.EstimatedTokens, Cancelled: false));
        }
        finally
        {
            _turnActive = false;
        }
    }

    /// <summary>Cancels the running turn (equivalent to Ctrl+C in the CLI).</summary>
    public void CancelTurn() => _turnCts?.Cancel();

    /// <summary>Switches the active model. Returns false with an error when unknown.</summary>
    public bool TrySelectModel(string modelRef, out string? error)
        => _runtime.TrySelectModel(modelRef, out error);

    public void SetThinking(string? effort)
    {
        if (_runtime.TrySetThinking(effort, out var error)) return;

        throw new ArgumentOutOfRangeException(nameof(effort),
            error ?? $"'{effort}' is not supported by {_runtime.Model.DisplayName}.");
    }

    public void SetShowReasoning(bool show) => _runtime.ShowReasoning = show;

    public string? NewSession(bool saveCurrent = false) => _runtime.NewSession(saveCurrent);

    public bool ResumeSession(string id) => _runtime.ResumeSession(id);

    public string SaveSession(string? id = null) => _runtime.SaveSession(id);

    public IReadOnlyList<SessionInfo> ListSessions() => _runtime.Store.List();

    public SessionInfo? LatestSession() => _runtime.Store.Latest();

    public bool CanUndo => _runtime.Snapshots.CanUndo;
    public int UndoDepth => _runtime.Snapshots.UndoDepth;
    public IReadOnlyList<string> UndoableFiles => _runtime.Snapshots.UndoableFiles;

    /// <summary>Rolls back the last turn's file changes; returns the restored paths.</summary>
    public IReadOnlyList<string> Undo() => _runtime.Snapshots.UndoLastTurn();

    public AgentsMdReport ReloadInstructions() => _runtime.ReloadInstructions();

    public async Task<CompressionReport> CompactAsync(
        string? focus = null,
        CancellationToken ct = default)
        => await _runtime.Session.CompressAsync(_runtime.CompactionChatClient, focus, ct);

    public IReadOnlyList<SubagentTask> ListSubagents() => _runtime.Subagents.List();
    public SubagentTask? GetSubagent(string id) => _runtime.Subagents.Get(id);
    public IReadOnlyList<BackgroundCommand> ListBackgroundCommands() => _runtime.Background.All;
    public bool CancelSubagent(string id) => _runtime.Subagents.Cancel(id);

    /// <summary>The current session's todo list; follows session switches.</summary>
    public TodoList Todos => _runtime.Todos;

    /// <summary>Current plan, as an immutable snapshot.</summary>
    public TodoSnapshot ReadTodos() => _runtime.Todos.Snapshot;

    /// <summary>
    /// Sends a follow-up instruction to a running subagent; delivered after its current
    /// turn. Returns false when the task is finished or the inbox is full.
    /// </summary>
    public bool SendMessageToSubagent(string id, string message) => _runtime.Subagents.SendMessage(id, message);

    /// <summary>Continues a finished subagent task with its history; returns the new id.</summary>
    public string ResumeSubagent(string id, string instructions) => _runtime.Subagents.Resume(id, instructions);

    public bool KillBackgroundCommand(string id) => _runtime.Background.Kill(id);

    /// <summary>Live context/session snapshot for the status bar.</summary>
    public SessionSnapshot ReadSession()
    {
        var s = _runtime.Session;
        return new SessionSnapshot(
            s.UsageRatio, s.IsCompressed, s.EstimatedTokens, s.MaxContextTokens,
            s.OriginalHistory.Count, s.CompressedHistory.Count, s.CompressionCount);
    }

    public void OnCall(ToolCallInfo call) => ToolCall?.Invoke(call);
    public void OnResult(ToolResultInfo result) => ToolResult?.Invoke(result);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _runtime.Subagents.TaskCompleted -= OnSubagentCompleted;
        _runtime.Subagents.TaskStarted -= OnSubagentStarted;
        _runtime.Subagents.TaskNotified -= OnSubagentNotified;
        _turnCts?.Cancel();
        _turnCts?.Dispose();
        _runtime.Dispose();
    }
}

/// <summary>Immutable view of the session state for status rendering.</summary>
public sealed record SessionSnapshot(
    double UsageRatio,
    bool IsCompressed,
    int EstimatedTokens,
    int MaxContextTokens,
    int OriginalCount,
    int CompressedCount,
    int CompressionCount);
