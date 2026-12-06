using Microsoft.Extensions.AI;
using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Core.Subagents;
using Altlas.Tools;

namespace Altlas.Cli;

/// <summary>
/// Owns everything that changes while the CLI runs: configuration, credentials, the
/// active model, the session, the agent engine and the tool guard. Building the engine
/// here (instead of inline in the REPL) keeps model switching and instruction reloading
/// in one place.
/// </summary>
public sealed class AgentRuntime : IDisposable
{
    private readonly ToolRecorder _recorder = new();
    private readonly IToolObserver? _toolObserver;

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

        // Build subagent infrastructure
        var subagentDefinitions = BuildSubagentDefinitions(config);
        var subagentRunner = BuildSubagentRunner(config);
        Subagents = new SubagentManager(subagentRunner);

        Tools = ToolRegistry.CreateTools(workingDirectory, Background, Subagents, subagentDefinitions);
        Snapshots = new FileSnapshotStore();
        Store = new SessionStore();

        // Tools run without confirmation; snapshots make the turn reversible with /undo.
        Guard = new ToolGuard(Snapshots, ResolvePath)
            .AddObserver(_recorder);

        if (toolObserver is not null)
            Guard.AddObserver(toolObserver);

        var resolved = config.ResolveModelWithProvider(config.DefaultModel)
            ?? throw new InvalidOperationException(
                $"Default model '{config.DefaultModel}' was not found. Available: {string.Join(", ", config.GetAllModelRefs())}");

        Model = resolved.Model;
        Provider = resolved.Provider;
        ChatClient = ChatClientFactory.CreateChatClient(Provider, Model);

        Session = new SessionManager(config.CompressionThreshold, Model.EffectiveMaxContextTokens);
        Instructions = ComposeInstructions();
        Engine = BuildEngine();
    }

    public AppConfig Config { get; }
    public ConfigLocation ConfigLocation { get; }
    public CredentialResolution Credentials { get; }
    public string WorkingDirectory { get; }
    public IList<ToolRegistration> Tools { get; }
    public FileSnapshotStore Snapshots { get; }
    public SessionStore Store { get; }
    public ToolGuard Guard { get; }

    /// <summary>Tracks commands started with StartBackgroundCommand; killed on dispose.</summary>
    public BackgroundCommandManager Background { get; }

    /// <summary>Manages background subagent tasks; cancelled on dispose.</summary>
    public SubagentManager Subagents { get; }

    public ModelEntry Model { get; private set; }
    public ProviderConfig Provider { get; private set; }
    public IChatClient ChatClient { get; private set; }
    public SessionManager Session { get; private set; }
    public AgentEngine Engine { get; private set; }
    public string Instructions { get; private set; }
    public string ModelRef => $"{ProviderId}:{Model.Id}";

    /// <summary>Id of the session currently in memory (null when never saved).</summary>
    public string? SessionId { get; private set; }

    /// <summary>Provider id of the active model, resolved from the configuration.</summary>
    public string ProviderId =>
        Config.Providers.FirstOrDefault(p => p.Value.Models.Any(m => m.Id == Model.Id)).Key
        ?? Config.Providers.Keys.FirstOrDefault()
        ?? "unknown";

    /// <summary>Current thinking effort, or null when disabled.</summary>
    public string? ThinkingEffort => Engine.ThinkingEffort;

    /// <summary>
    /// When false, reasoning content is not streamed to the UI. Some providers emit
    /// reasoning regardless of the effort parameter, so this is separate from
    /// <see cref="AgentEngine.ThinkingEffort"/>.
    /// </summary>
    public bool ShowReasoning { get; set; } = true;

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

    private Action<string>? _onThinking;
    private Action<string>? _onText;
    private Action<CompressionReport>? _onCompression;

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
        var resolved = Config.ResolveModelWithProvider(modelRef);
        if (resolved is null)
        {
            error = $"Model '{modelRef}' not found. Run /model to list available models.";
            return false;
        }

        var previousClient = ChatClient;

        Model = resolved.Value.Model;
        Provider = resolved.Value.Provider;
        ChatClient = ChatClientFactory.CreateChatClient(Provider, Model);

        // The previous client holds an HttpClient; release it now that we switched.
        (previousClient as IDisposable)?.Dispose();

        // A new context window means a new compression budget for the same history.
        var session = new SessionManager(Config.CompressionThreshold, Model.EffectiveMaxContextTokens);
        session.ReplaceHistory(Session.OriginalHistory);
        Session = session;

        Engine = BuildEngine();
        error = null;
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
        Snapshots.Clear();
        SessionId = null;
        Engine = BuildEngine();
    }

    /// <summary>
    /// Loads a persisted session. Returns false when the id is unknown.
    /// </summary>
    public bool ResumeSession(string id)
    {
        var loaded = Store.Load(id, Config.CompressionThreshold, Model.EffectiveMaxContextTokens);
        if (loaded is null)
            return false;

        Session = loaded;
        SessionId = id;
        Snapshots.Clear();
        Engine = BuildEngine();
        return true;
    }

    /// <summary>Persists the current session and returns its id.</summary>
    public string SaveSession(string? id = null)
    {
        SessionId = Store.Save(Session, id ?? SessionId);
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

    /// <summary>
    /// Builds subagent definitions from configuration. Returns a dictionary keyed by name.
    /// </summary>
    private static IReadOnlyDictionary<string, SubagentDefinition> BuildSubagentDefinitions(AppConfig config)
    {
        var definitions = new Dictionary<string, SubagentDefinition>(StringComparer.OrdinalIgnoreCase);

        foreach (var def in config.Subagents)
        {
            if (string.IsNullOrWhiteSpace(def.Name))
                continue;

            // Avoid duplicates; first definition wins.
            if (!definitions.ContainsKey(def.Name))
                definitions[def.Name] = def;
        }

        return definitions;
    }

    /// <summary>
    /// Builds the subagent runner. The runner creates isolated sessions and engines
    /// for each subagent task, using the subagent's configured model or inheriting
    /// the main model when none is specified.
    /// </summary>
    private SubagentRunner BuildSubagentRunner(AppConfig config)
    {
        return new SubagentRunner(async (definition, taskDescription, ct) =>
        {
            // Resolve the model for this subagent
            ModelEntry subagentModel;
            ProviderConfig subagentProvider;

            if (!string.IsNullOrWhiteSpace(definition.Model))
            {
                var resolved = config.ResolveModelWithProvider(definition.Model);
                if (resolved is null)
                {
                    // Fall back to main model if configured model not found
                    var mainResolved = config.ResolveModelWithProvider(config.DefaultModel);
                    if (mainResolved is null)
                        throw new InvalidOperationException("No valid model configuration found.");
                    subagentModel = mainResolved!.Value.Model;
                    subagentProvider = mainResolved!.Value.Provider;
                }
                else
                {
                    subagentModel = resolved!.Value.Model;
                    subagentProvider = resolved!.Value.Provider;
                }
            }
            else
            {
                // Inherit main model
                var mainResolved = config.ResolveModelWithProvider(config.DefaultModel);
                if (mainResolved is null)
                    throw new InvalidOperationException("No valid default model configuration found.");
                subagentModel = mainResolved.Value.Model;
                subagentProvider = mainResolved.Value.Provider;
            }

            // Create isolated chat client and session for the subagent
            var chatClient = ChatClientFactory.CreateChatClient(subagentProvider, subagentModel);
            var session = new SessionManager(config.CompressionThreshold, subagentModel.EffectiveMaxContextTokens);

            // Build tools for the subagent (filtered by AllowedTools if specified)
            var allTools = ToolRegistry.CreateTools(WorkingDirectory, null);
            var filteredTools = definition.AllowedTools is { Count: > 0 }
                ? allTools.Where(t => definition.AllowedTools.Contains(t.Tool.Name, StringComparer.OrdinalIgnoreCase)).ToList()
                : allTools;

            // Remove subagent tools from subagent's tool list to prevent recursion
            filteredTools = filteredTools
                .Where(t => !t.Tool.Name.StartsWith("StartSubagent", StringComparison.OrdinalIgnoreCase) &&
                           !t.Tool.Name.StartsWith("GetSubagentResult", StringComparison.OrdinalIgnoreCase) &&
                           !t.Tool.Name.StartsWith("ListSubagents", StringComparison.OrdinalIgnoreCase) &&
                           !t.Tool.Name.StartsWith("CancelSubagent", StringComparison.OrdinalIgnoreCase))
                .ToList();

            // Build instructions: subagent instructions + task
            var instructions = string.IsNullOrWhiteSpace(definition.Instructions)
                ? "You are a subagent. Complete the given task using the available tools. Return a concise final answer when done."
                : definition.Instructions;

            // Create engine and run
            var engine = new AgentEngine(
                chatClient,
                session,
                filteredTools,
                instructions: instructions);

            engine.ThinkingEffort = subagentModel.ThinkingEffort;
            engine.ThinkingLevelMap = subagentModel.ThinkingLevelMap;
            engine.MaxTokens = subagentModel.MaxTokens;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            
            // Run the subagent task - this is the actual task description passed to the subagent
            var resultText = await engine.RunAsync(taskDescription, ct);
            sw.Stop();

            return new SubagentRunOutcome(
                resultText,
                1, // Single turn for now
                0, // Tool calls not tracked in single RunAsync
                sw.Elapsed,
                false);
        });
    }

    public void Dispose()
    {
        (Engine as IDisposable)?.Dispose();
        (ChatClient as IDisposable)?.Dispose();

        // Nothing should outlive the CLI: a detached dev server left behind by a
        // background command would keep running after the process is gone.
        Background.Dispose();
        Subagents.Dispose();
    }
}
