using Microsoft.Extensions.AI;
using Altlas.Core;
using Altlas.Core.Configuration;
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
    private readonly IToolObserver? _toolObserver;
    private readonly ModelManager _models;
    private readonly FileSnapshotStore _snapshots;
    private readonly SessionStore _store;
    private readonly SubagentFactory _subagentFactory;

    public AgentRuntime(
        AppConfig config,
        ConfigLocation configLocation,
        CredentialResolution credentials,
        string workingDirectory,
        IToolObserver? toolObserver = null)
    {
        Config = config;
        ConfigLocation = configLocation;
        Credentials = credentials;
        WorkingDirectory = workingDirectory;
        _toolObserver = toolObserver;

        // Owned here so Dispose can stop background tasks when the CLI exits.
        Background = new BackgroundCommandManager(workingDirectory);

        // Build subagent infrastructure via the factory
        _subagentFactory = new SubagentFactory(config, workingDirectory);
        var subagentDefinitions = _subagentFactory.BuildDefinitions();
        var subagentRunner = _subagentFactory.BuildRunner();
        Subagents = new SubagentManager(subagentRunner);

        Tools = ToolRegistry.CreateTools(workingDirectory, Background, Subagents, subagentDefinitions);
        _snapshots = new FileSnapshotStore();
        _store = new SessionStore(workspaceDirectory: workingDirectory);

        // Tools run without confirmation; snapshots make the turn reversible with /undo.
        Guard = new ToolGuard(_snapshots, ResolvePath)
            .AddObserver(_recorder);

        if (toolObserver is not null)
            Guard.AddObserver(toolObserver);

        // Initialize model via ModelManager
        _models = new ModelManager(config);
        _models.Initialize();

        Session = new SessionManager(config.CompressionThreshold, _models.Model.EffectiveMaxContextTokens);
        Instructions = ComposeInstructions();
        Engine = BuildEngine();
    }

    public AppConfig Config { get; }
    public ConfigLocation ConfigLocation { get; }
    public CredentialResolution Credentials { get; }
    public string WorkingDirectory { get; }
    public IList<ToolRegistration> Tools { get; }
    public FileSnapshotStore Snapshots => _snapshots;
    public SessionStore Store => _store;
    public ToolGuard Guard { get; }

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

    /// <summary>Convenience: model reference string.</summary>
    public string ModelRef => _models.ModelRef;

    public SessionManager Session { get; private set; }
    public AgentEngine Engine { get; private set; }
    public string Instructions { get; private set; }

    /// <summary>Id of the session currently in memory (null when never saved).</summary>
    public string? SessionId { get; private set; }

    /// <summary>Current thinking effort, or null when disabled.</summary>
    public string? ThinkingEffort => Engine.ThinkingEffort;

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

    /// <summary>Rebuilds the agent engine, preserving the session.</summary>
    public AgentEngine BuildEngine()
    {
        var engine = new AgentEngine(
            ChatClient,
            Session,
            Tools,
            onThinking: chunk =>
            {
                // Read at call time so --no-thinking can be toggled without rebuilding.
                if (ShowReasoning)
                    _onThinking?.Invoke(chunk);
            },
            instructions: Instructions,
            onText: chunk => _onText?.Invoke(chunk),
            guard: Guard,
            onCompression: report => _onCompression?.Invoke(report),
            recorder: _recorder);

        engine.ThinkingEffort = Model.ThinkingEffort;
        engine.ThinkingLevelMap = Model.ThinkingLevelMap;
        engine.MaxTokens = Model.MaxTokens;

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

        // A new context window means a new compression budget for the same history.
        var session = new SessionManager(Config.CompressionThreshold, Model.EffectiveMaxContextTokens);
        session.ReplaceHistory(Session.OriginalHistory);
        Session = session;

        Engine = BuildEngine();
        return true;
    }

    /// <summary>Re-reads AGENTS.md and rebuilds the engine with the new instructions.</summary>
    public AgentsMdReport ReloadInstructions()
    {
        Instructions = ComposeInstructions();
        Engine = BuildEngine();
        return AgentsMdLoader.LoadReport(WorkingDirectory);
    }

    /// <summary>Starts a fresh session, keeping the current model.</summary>
    public void NewSession()
    {
        Session = new SessionManager(Config.CompressionThreshold, Model.EffectiveMaxContextTokens);
        _snapshots.Clear();
        SessionId = null;
        Engine = BuildEngine();
    }

    /// <summary>
    /// Loads a persisted session. Returns false when the id is unknown.
    /// </summary>
    public bool ResumeSession(string id)
    {
        var loaded = _store.Load(id, Config.CompressionThreshold, Model.EffectiveMaxContextTokens);
        if (loaded is null)
            return false;

        Session = loaded;
        SessionId = id;
        _snapshots.Clear();
        Engine = BuildEngine();
        return true;
    }

    /// <summary>Persists the current session and returns its id.</summary>
    public string SaveSession(string? id = null)
    {
        SessionId = _store.Save(Session, id ?? SessionId);
        return SessionId;
    }

    /// <summary>Composes the system instructions: AGENTS.md plus the runtime environment block.</summary>
    private string ComposeInstructions()
    {
        var agentsMd = AgentsMdLoader.LoadInstructions(WorkingDirectory);
        var env = EnvironmentInfoBuilder.Build(WorkingDirectory);
        return string.IsNullOrEmpty(agentsMd) ? env : agentsMd + "\n\n" + env;
    }

    private string ResolvePath(string path) =>
        System.IO.Path.IsPathRooted(path)
            ? path
            : System.IO.Path.GetFullPath(System.IO.Path.Combine(WorkingDirectory, path));

    public void Dispose()
    {
        Engine?.Dispose();
        Engine = null!;
        _models.DisposeClient();
        Background.Dispose();
        Subagents.Dispose();
    }
}
