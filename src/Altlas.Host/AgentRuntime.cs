using Microsoft.Extensions.AI;
using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Core.Logging;
using Altlas.Core.Subagents;
using Altlas.Tools;

namespace Altlas.Host;

/// <summary>
/// Owns the mutable runtime state: model, session, engine, tool guard, and background
/// infrastructure. Delegates model lifecycle to <see cref="ModelManager"/> and subagent
/// construction to <see cref="SubagentFactory"/>.
/// </summary>
public sealed class AgentRuntime : IDisposable
{
    private readonly ToolRecorder _recorder = new();
    private readonly SessionTranscriptObserver _transcriptObserver = new();
    private readonly IToolObserver? _toolObserver;
    private readonly ModelManager _models;
    private readonly FileSnapshotStore _snapshots;
    private readonly SessionStore _store;
    private readonly SubagentFactory _subagentFactory;
    private readonly LocalMcpServerManager _mcpServers;
    private readonly IList<ITool> _builtInTools;
    private AgentEngine? _engine;
    private bool _resetAgentSession;
    private readonly Action<RetryInfo>? _onRetry;

    /// <param name="sessionId">
    /// Id for the session about to start. Passed in when the caller already named it (the CLI
    /// does, so the log file is named after the session from the first entry); null picks a
    /// fresh id.
    /// </param>
    /// <param name="store">
    /// Session store to use instead of the per-workspace default. Tests point this at a temp
    /// directory so a run never touches the real session history.
    /// </param>
    public AgentRuntime(
        AppConfig config,
        ConfigLocation configLocation,
        CredentialResolution credentials,
        string workingDirectory,
        IToolObserver? toolObserver = null,
        Action<RetryInfo>? onRetry = null,
        Action<ToolProgressInfo>? onToolProgress = null,
        string? sessionId = null,
        SessionStore? store = null,
        ICommandApproval? commandApproval = null,
        IQuestionPrompt? questionPrompt = null)
    {
        Config = config;
        ConfigLocation = configLocation;
        Credentials = credentials;
        Workspace = new WorkspaceContext(workingDirectory);
        _toolObserver = toolObserver;
        _onRetry = onRetry;

        // Owned here so Dispose can stop background tasks when the CLI exits.
        Background = new BackgroundCommandManager(Workspace);

        // Build subagent infrastructure via the factory
        _subagentFactory = new SubagentFactory(config, Workspace)
        {
            OnRetry = onRetry,
        };
        var subagentDefinitions = _subagentFactory.BuildDefinitions();
        var subagentRunner = _subagentFactory.BuildRunner();
        Subagents = new SubagentManager(subagentRunner);

        // The session needs the model's context window, and the tools need the session
        // (they edit its todo list), so the model is initialized first.
        _models = new ModelManager(config)
        {
            OnRetry = onRetry,
            OnToolProgress = onToolProgress,
            // Resolved when the stream is parsed, by which time Tools is populated below.
            ToolProgressSpecs = ResolveToolProgressSpec,
        };

        try
        {
            _models.Initialize();
        }
        catch (Exception ex)
        {
            Log.Error("runtime", $"Model initialization failed (default '{config.DefaultModel}')", ex);
            throw;
        }

        Session = new SessionManager(
            config.CompressionThreshold,
            _models.Model.EffectiveMaxContextTokens,
            modelId: _models.Model.Id);
        _transcriptObserver.Session = Session;

        _mcpServers = LocalMcpServerManager.Connect(Workspace.BaseWorkspace);
        try
        {
            _subagentFactory.McpTools = () => _mcpServers.Tools;
            _builtInTools = ToolRegistry.CreateTools(
                Workspace, Background, Subagents, subagentDefinitions, config,
                onWorkingDirectoryChanged: OnWorkingDirectoryChangedByTool,
                questionPrompt: questionPrompt,
                // Resolved per call, so the tools follow the session that is open now: a
                // resume brings its own plan and a model switch keeps the current one.
                todos: () => Session.Todos);
            _snapshots = new FileSnapshotStore();
            _store = store ?? new SessionStore(workspaceDirectory: Workspace.BaseWorkspace);

            // Every file a mutating tool touches is snapshotted so /undo can restore it.
            // Shell commands that the heuristic sandbox flags wait for user confirmation.
            Guard = new ToolGuard(_snapshots, ResolvePath, Workspace, commandApproval)
                .AddObserver(_recorder)
                .AddObserver(_transcriptObserver);

            if (toolObserver is not null)
                Guard.AddObserver(toolObserver);

            // Save after every tool result so a long turn that is killed mid-work still
            // leaves the tool traffic it already produced on disk.
            _transcriptObserver.OnToolResultRecorded = TryCheckpoint;

            SessionId = string.IsNullOrWhiteSpace(sessionId) ? StartSessionId() : AdoptSessionId(sessionId);
            Instructions = ComposeInstructions();
            BuildEngine();

            Log.Info("runtime",
                $"Runtime ready | working directory '{workingDirectory}', model {ModelRef}, " +
                $"instructions {Instructions.Length} chars, {Tools.Count} tool(s) registered");
        }
        catch
        {
            // Discovery may already have started child processes.
            _mcpServers.Dispose();
            throw;
        }
    }

    public AppConfig Config { get; }

    /// <summary>Looks up a tool's declared live-progress policy by model-visible name.</summary>
    private ToolProgressSpec? ResolveToolProgressSpec(string toolName)
    {
        if (_builtInTools is null)
            return null;

        foreach (var tool in _builtInTools.Concat(_mcpServers.Tools))
        {
            if (string.Equals(tool.Name, toolName, StringComparison.OrdinalIgnoreCase))
                return tool.Progress;
        }

        return null;
    }

    public ConfigLocation ConfigLocation { get; }
    public CredentialResolution Credentials { get; }

    /// <summary>Shared directory context: base workspace (sessions) and current directory (tools).</summary>
    public WorkspaceContext Workspace { get; }

    /// <summary>Directory the process started in; sessions are partitioned by it.</summary>
    public string BaseWorkspace => Workspace.BaseWorkspace;

    /// <summary>Directory tools currently operate in; can change at run time.</summary>
    public string WorkingDirectory => Workspace.CurrentDirectory;

    /// <summary>The built-ins plus a snapshot of the MCP tools available now.</summary>
    public IList<ITool> Tools => _mcpServers.Tools is { Count: > 0 } mcpTools
        ? [.. _builtInTools, .. mcpTools]
        : _builtInTools;

    public bool IsMcpLoading => !_mcpServers.Completion.IsCompleted;

    /// <summary>Local MCP tools successfully discovered and registered for this runtime.</summary>
    public IReadOnlyList<LoadedMcpTool> McpTools => _mcpServers.LoadedTools;

    public FileSnapshotStore Snapshots => _snapshots;
    public SessionStore Store => _store;
    public ToolGuard Guard { get; }

    /// <summary>Sets the approval prompt used for sandbox-flagged shell commands.</summary>
    public void SetCommandApproval(ICommandApproval? approval) => Guard.CommandApproval = approval;

    /// <summary>
    /// Sets the front-end prompt used by the AskQuestion tool. The GUI wires this after
    /// construction because its view model owns the dialog.
    /// </summary>
    public void SetQuestionPrompt(IQuestionPrompt? prompt)
    {
        foreach (var tool in Tools.OfType<AskQuestionTool>())
            tool.Prompt = prompt;
    }

    /// <summary>Tracks commands started with StartBackgroundCommand; killed on dispose.</summary>
    public BackgroundCommandManager Background { get; }

    /// <summary>Manages background subagent tasks; cancelled on dispose.</summary>
    public SubagentManager Subagents { get; }

    /// <summary>Active model and chat client.</summary>
    public ModelManager Models => _models;

    /// <summary>Convenience: current model entry.</summary>
    public ModelEntry Model => _models.Model;

    /// <summary>Convenience: current provider config.</summary>
    public ProviderConfig Provider => _models.Provider;

    /// <summary>Convenience: current chat client.</summary>
    public IChatClient ChatClient => _models.ChatClient;

    /// <summary>Client used for compaction summaries (the active client unless configured otherwise).</summary>
    public IChatClient CompactionChatClient => _models.CompactionChatClient;

    /// <summary>Convenience: model reference string.</summary>
    public string ModelRef => _models.ModelRef;

    public SessionManager Session { get; private set; }
    public AgentEngine Engine => _engine ?? throw new InvalidOperationException("The agent engine is not initialized.");
    public string Instructions { get; private set; }

    /// <summary>
    /// The current session's todo list. It follows <see cref="Session"/>, so a new or
    /// resumed session brings its own plan with it.
    /// </summary>
    public TodoList Todos => Session.Todos;

    /// <summary>
    /// Id of the session currently in memory. Chosen when the session starts rather than when
    /// it is first saved, so the log file can be named after it and a log can be matched to
    /// the session it describes by name.
    /// </summary>
    public string? SessionId { get; private set; }

    /// <summary>Current thinking effort, or null when disabled.</summary>
    public string? ThinkingEffort => Engine.ThinkingEffort;

    /// <summary>
    /// Error from the last attempt to write a runtime choice back to the config file,
    /// or null when the write succeeded. The choice is still applied when this is set.
    /// </summary>
    public string? LastConfigWriteError { get; private set; }

    /// <summary>
    /// When false, reasoning content is not streamed to the UI. Some providers emit
    /// reasoning regardless of the effort parameter, so this is separate from
    /// <see cref="AgentEngine.ThinkingEffort"/>.
    /// </summary>
    public bool ShowReasoning { get; set; } = true;

    private Action<string>? _onThinking;
    private Action<string>? _onText;
    private Action<CompressionReport>? _onCompression;

    /// <summary>Wires the streaming callbacks the engine uses (safe to call after construction).</summary>
    public void SetCallbacks(
        Action<string>? onThinking,
        Action<string>? onText,
        Action<CompressionReport>? onCompression)
    {
        _onThinking = onThinking;
        _onText = onText;
        _onCompression = onCompression;
    }

    /// <summary>Rebuilds the agent engine, preserving the session and the framework session.</summary>
    public AgentEngine BuildEngine()
    {
        // A new conversation drops the framework session; a rebuild (model switch,
        // instruction reload) keeps the one the current engine is using.
        var agentSession = _resetAgentSession ? null : _engine?.AgentSession;
        _resetAgentSession = false;

        var engine = new AgentEngine(
            ChatClient,
            Session,
            _builtInTools,
            additionalTools: () => _mcpServers.Tools,
            onThinking: chunk =>
            {
                // Read at call time so --no-thinking can be toggled without rebuilding.
                // Record only what was actually shown, so a resumed transcript matches
                // the conversation the user watched.
                if (ShowReasoning)
                {
                    Session.AppendThinking(chunk);
                    _onThinking?.Invoke(chunk);
                }
            },
            instructions: Instructions,
            onText: chunk => _onText?.Invoke(chunk),
            guard: Guard,
            onCompression: report => _onCompression?.Invoke(report),
            recorder: _recorder,
            compactionChatClient: CompactionChatClient,
            extraReasoningFields: Provider.Compat?.ReasoningFields,
            agentSession: agentSession,
            supportsReasoningSummary: string.Equals(Provider.Api, "openai-responses", StringComparison.OrdinalIgnoreCase),
            onCheckpoint: TryCheckpoint,
            emptyReplyMaxRetries: Config.EffectiveRateLimitMaxRetries,
            emptyReplyBaseDelay: Config.EffectiveRateLimitBaseDelay,
            onRetry: info => _onRetry?.Invoke(info));

        engine.ThinkingEffort = Model.ThinkingEffort;
        engine.SupportedEfforts = Model.ThinkingEfforts;
        engine.MaxTokens = Model.MaxTokens;

        _engine = engine;
        return engine;
    }

    /// <summary>
    /// Switches the active model, preserving the conversation.
    /// Returns false (with <paramref name="error"/>) when the reference is unknown.
    /// </summary>
    public bool TrySelectModel(string modelRef, out string? error)
    {
        if (!_models.TrySelectModel(modelRef, out error))
            return false;

        // Persist the choice so the next launch opens the same model.
        Config.DefaultModel = _models.ModelRef;
        Persist(path => ConfigWriter.SaveDefaultModel(path, _models.ProviderId, Model.Id));

        // A new context window means a new compression budget for the same history.
        // Carry the compaction checkpoint over so switching models does not throw away
        // the summary or re-expand the context.
        var session = new SessionManager(
            Config.CompressionThreshold,
            Model.EffectiveMaxContextTokens,
            modelId: Model.Id);
        session.Restore(
            Session.OriginalHistory,
            Session.CompressionSummary,
            Session.CompactionThrough,
            Session.CompressionCount);
        session.ReplaceTranscript(Session.Transcript);

        // The plan belongs to the conversation, not to the model: the new session continues
        // the same list object, so ids stay valid and every listener (the GUI panel, the
        // console) stays attached instead of watching an orphan.
        session.AdoptTodosFrom(Session);

        Session = session;
        _transcriptObserver.Session = Session;

        BuildEngine();
        return true;
    }

    /// <summary>
    /// Sets the thinking effort and persists it on the active model, so it survives a
    /// restart and switching away and back. Returns false when the level is unsupported.
    /// </summary>
    public bool TrySetThinking(string? effort, out string? error)
    {
        if (!Engine.SetThinking(effort))
        {
            error = $"Invalid level '{effort}'. Use: {string.Join(", ", Model.ThinkingEffortChoices)}.";
            return false;
        }

        // Keep the model entry in sync so BuildEngine (model switch) reuses the level.
        Model.ThinkingEffort = Engine.ThinkingEffort;
        Persist(path => ConfigWriter.SaveThinkingEffort(
            path, _models.ProviderId, Model.Id, Model.ThinkingEffort));

        error = null;
        return true;
    }

    /// <summary>
    /// Switches the directory tools operate in, keeping the base workspace (and therefore
    /// the session store) unchanged. Reloads AGENTS.md and rebuilds the engine so the
    /// system instructions describe the new directory.
    /// </summary>
    public bool TrySwitchWorkingDirectory(string path, out string? error)
    {
        if (!Workspace.TrySet(path, out error))
            return false;

        Instructions = ComposeInstructions();
        BuildEngine();

        Log.Info("runtime", $"Working directory switched to '{Workspace.CurrentDirectory}'");
        error = null;
        return true;
    }

    /// <summary>Re-reads AGENTS.md and rebuilds the engine with the new instructions.</summary>
    public AgentsMdReport ReloadInstructions()
    {
        Instructions = ComposeInstructions();
        BuildEngine();

        var report = AgentsMdLoader.LoadReport(WorkingDirectory);
        Log.Info("runtime",
            report.Found
                ? $"Instructions reloaded: {report.FileCount} AGENTS.md file(s), {report.Characters:N0} chars"
                : "Instructions reloaded: no AGENTS.md found");

        return report;
    }

    /// <summary>
    /// Starts a fresh session, keeping the current model. When <paramref name="saveCurrent"/>
    /// is true and the current session has messages, it is persisted first so the previous
    /// conversation survives in the session store and can be resumed later.
    /// </summary>
    /// <returns>The id of the saved previous session, or null when nothing was saved.</returns>
    public string? NewSession(bool saveCurrent = false)
    {
        Log.Info("runtime", "Starting a new session");

        string? savedId = null;
        if (saveCurrent && Session.OriginalHistory.Count > 0)
        {
            try
            {
                savedId = SaveSession();
            }
            catch (Exception ex) when (ex is System.IO.IOException or System.UnauthorizedAccessException)
            {
                Log.Warning("runtime", $"Could not save the previous session before starting a new one: {ex.Message}");
            }
        }

        Session = new SessionManager(
            Config.CompressionThreshold,
            Model.EffectiveMaxContextTokens,
            modelId: Model.Id);
        _transcriptObserver.Session = Session;
        _snapshots.Clear();
        Workspace.FileReads?.Clear();
        SessionId = StartSessionId();
        _resetAgentSession = true;
        BuildEngine();
        return savedId;
    }

    /// <summary>
    /// Picks the id for a session that is about to start and points the log at it, so the log
    /// file is named after the session and the two can be matched by name.
    /// </summary>
    private string StartSessionId() => AdoptSessionId(SessionStore.NewSessionId());

    /// <summary>
    /// Takes <paramref name="id"/> as the current session's id and points the log at it. Used
    /// both for a fresh session and for one the caller named, so every path ends with the log
    /// file and the session agreeing on the same id.
    /// </summary>
    private static string AdoptSessionId(string id)
    {
        Log.UseRunId(id);
        Log.Info("session", $"Session '{id}' started; logging to '{id}.log'");
        return id;
    }

    /// <summary>
    /// Loads a persisted session. Returns false when the id is unknown.
    /// </summary>
    public bool ResumeSession(string id)
    {
        var loaded = _store.LoadWithMetadata(
            id,
            Config.CompressionThreshold,
            Model.EffectiveMaxContextTokens,
            Model.Id);
        if (loaded is null)
        {
            Log.Warning("runtime", $"Session '{id}' could not be loaded (missing or unreadable)");
            return false;
        }

        Session = loaded.Session;
        _transcriptObserver.Session = Session;
        SessionId = id;

        // The conversation just became this session again, so the log follows it: entries from
        // here on belong to 'id' and are written to that session's log file.
        Log.UseRunId(id);
        _snapshots.Clear();
        Workspace.FileReads?.Clear();

        // Put the tools back in the directory the session was saved in. A worktree that
        // has since been removed falls back to the base workspace instead of failing.
        RestoreWorkingDirectory(loaded);

        _resetAgentSession = true;
        Instructions = ComposeInstructions();
        BuildEngine();

        Log.Info("runtime",
            $"Resumed session '{id}': {Session.OriginalHistory.Count} message(s), " +
            $"~{Session.EstimatedTokens:N0} tokens, {Session.Transcript.Count} transcript event(s)" +
            (Session.IsCompressed ? ", compressed" : string.Empty));

        return true;
    }

    /// <summary>Persists the current session and returns its id.</summary>
    /// <param name="id">Explicit id to write, or null to reuse the current session id.</param>
    /// <param name="checkpoint">
    /// True for a mid-turn checkpoint (turn start, after a tool result). Those happen
    /// many times per turn, so they log at Debug instead of spamming the log with saves.
    /// </param>
    public string SaveSession(string? id = null, bool checkpoint = false)
    {
        var saved = _store.Save(
            Session,
            id ?? SessionId,
            BaseWorkspace,
            Workspace.CurrentDirectory,
            checkpoint: checkpoint,
            prune: !checkpoint);

        // An explicit id overrides the one the session started with; the log follows it so
        // the two still agree on one name.
        if (!string.Equals(saved, SessionId, StringComparison.Ordinal))
            Log.UseRunId(saved);

        SessionId = saved;

        if (checkpoint)
            Log.Debug("runtime",
                $"Session checkpoint '{SessionId}': {Session.OriginalHistory.Count} message(s), " +
                $"{Session.Transcript.Count} transcript event(s)");
        else
            Log.Info("runtime",
                $"Session saved as '{SessionId}': {Session.OriginalHistory.Count} message(s), " +
                $"cwd '{Workspace.CurrentDirectory}'");
        return saved;
    }

    /// <summary>
    /// Mid-turn persistence: called when a turn starts and after every tool result. A
    /// failure is only logged, never propagated, so saving can never break a turn. When
    /// there is nothing to record (no history and no transcript) it is a no-op.
    /// </summary>
    private void TryCheckpoint()
    {
        if (Session.OriginalHistory.Count == 0 && Session.Transcript.Count == 0)
            return;

        try
        {
            SaveSession(checkpoint: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning("runtime", $"Could not save the session checkpoint: {ex.Message}");
        }
    }

    /// <summary>
    /// Applied after the model's SwitchWorkingDirectory tool moves the tools: rebuilds the
    /// instructions for the new directory. The current turn keeps the instructions it
    /// started with; the next request uses the new ones.
    /// </summary>
    private void OnWorkingDirectoryChangedByTool(string directory)
    {
        Instructions = ComposeInstructions();
        BuildEngine();
        Log.Info("runtime", $"Instructions reloaded after tool switched the working directory to '{directory}'");
    }

    /// <summary>
    /// Restores the working directory recorded in a session. Missing directories (a cleaned
    /// up worktree) or legacy sessions without a header leave the current directory intact.
    /// </summary>
    private void RestoreWorkingDirectory(LoadedSession loaded)
    {
        if (loaded.CurrentDirectory is not { Length: > 0 } directory)
            return;

        if (Workspace.TrySet(directory, out _))
        {
            Log.Info("runtime", $"Session working directory restored: '{directory}'");
            return;
        }

        Log.Warning("runtime",
            $"Session working directory '{directory}' no longer exists; falling back to '{BaseWorkspace}'");
        Workspace.TrySet(BaseWorkspace, out _);
    }

    /// <summary>Composes the system instructions: AGENTS.md, the runtime environment block, and the subagent catalogue.</summary>
    private string ComposeInstructions() =>
        AgentInstructions.Compose(WorkingDirectory, _subagentFactory.BuildDelegationInstructions());

    private string ResolvePath(string path) => Workspace.Resolve(path);

    /// <summary>
    /// Runs a config-file write, keeping the failure out of the caller's way: the
    /// selection is applied in memory regardless, and the error is surfaced separately.
    /// </summary>
    private void Persist(Action<string> write)
    {
        try
        {
            write(ConfigLocation.Path);
            LastConfigWriteError = null;
            Log.Debug("config", $"Config updated at '{ConfigLocation.Path}'");
        }
        catch (Exception ex) when (ex is System.IO.IOException
            or System.UnauthorizedAccessException
            or System.Text.Json.JsonException
            or InvalidOperationException)
        {
            // The change is applied in memory; the file just will not remember it.
            LastConfigWriteError = $"Could not update '{ConfigLocation.Path}': {ex.Message}";
            Log.Warning("config", $"Could not write '{ConfigLocation.Path}'; the change applies only to this run", ex);
        }
    }

    public void Dispose()
    {
        Log.Info("runtime", "Runtime shutting down");

        // The engine owns no disposable resources (its chat client is disposed by
        // ModelManager below; the session and guard live here), so there is nothing
        // to release on the engine itself.
        _models.DisposeClient();
        Background.Dispose();
        Subagents.Dispose();
        _mcpServers.Dispose();
    }

    /// <summary>
    /// Stable tool observer: it always forwards to the runtime's current session, so rebuilding
    /// the engine or switching sessions never registers duplicate observers on the shared guard.
    /// </summary>
    private sealed class SessionTranscriptObserver : IToolObserver
    {
        public SessionManager? Session { get; set; }

        /// <summary>Invoked after a tool result is recorded, to checkpoint the session.</summary>
        public Action? OnToolResultRecorded { get; set; }

        public void OnCall(ToolCallInfo call) => Session?.RecordToolCall(call);

        public void OnResult(ToolResultInfo result)
        {
            Session?.RecordToolResult(result);
            OnToolResultRecorded?.Invoke();
        }
    }
}
