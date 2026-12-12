using System.Diagnostics;
using Microsoft.Extensions.AI;
using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Core.Subagents;
using Altlas.Tools;

namespace Altlas.Host;

/// <summary>
/// Builds subagent definitions and the runner that executes them. Each run gets an
/// isolated session, engine, chat client, and background-command manager. The runner
/// wires the engine's streaming and tool traffic into the task's live event stream and
/// display transcript, executes the steering loop (queued follow-up messages are
/// delivered at turn boundaries), exposes the NotifyParent channel, and persists the
/// session so finished tasks can be resumed or audited.
/// </summary>
public sealed class SubagentFactory
{
    private const string DefaultInstructions =
        "You are a subagent. Complete the given task using the available tools. " +
        "Return a concise final answer when done. You may receive follow-up instructions " +
        "from the main agent or user while you work; incorporate them into the task. " +
        "If you are blocked, need a decision, or have important intermediate findings, " +
        "use the NotifyParent tool instead of guessing.";

    /// <summary>
    /// Tools that would let a subagent spawn more subagents or control other tasks. They
    /// are always removed so delegation cannot recurse without bound. NotifyParent is
    /// deliberately absent: it is the subagent's own uplink and is added per run.
    /// </summary>
    private static readonly HashSet<string> SubagentToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "StartSubagent",
        "ListSubagents",
        "CancelSubagent",
        "MessageSubagent",
        "ResumeSubagent",
    };

    private readonly AppConfig _config;
    private readonly string _workingDirectory;
    private SessionStore? _subagentStore;

    public SubagentFactory(AppConfig config, string workingDirectory)
    {
        _config = config;
        _workingDirectory = workingDirectory;
    }

    /// <summary>
    /// Builds subagent definitions from configuration, keyed by name (case-insensitive).
    /// </summary>
    public IReadOnlyDictionary<string, SubagentDefinition> BuildDefinitions()
    {
        var definitions = new Dictionary<string, SubagentDefinition>(StringComparer.OrdinalIgnoreCase);

        foreach (var def in _config.Subagents)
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
    /// Builds the subagent runner. Each task gets an isolated session, engine, chat
    /// client, and background-command manager, all disposed when the task ends.
    /// </summary>
    public SubagentRunner BuildRunner()
    {
        return new SubagentRunner(async (task, ct) =>
        {
            var (subagentModel, subagentProvider) = ResolveSubagentModel(task.Definition, task.ModelOverride);

            IChatClient? chatClient = null;
            AgentEngine? engine = null;
            SessionManager? session = null;
            var background = new BackgroundCommandManager(_workingDirectory);

            try
            {
                chatClient = ChatClientFactory.CreateChatClient(subagentProvider, subagentModel);
                session = new SessionManager(
                    _config.CompressionThreshold,
                    subagentModel.EffectiveMaxContextTokens);

                // A resumed run continues from the source task's persisted history.
                if (task.ResumeSourceId is { } sourceId)
                    SeedFromPreviousRun(session, task, sourceId);

                // Build tools for the subagent (filtered by AllowedTools if specified).
                var allTools = ToolRegistry.CreateTools(_workingDirectory, background);
                var filteredTools = task.Definition.AllowedTools is { Count: > 0 }
                    ? allTools
                        .Where(t => task.Definition.AllowedTools.Contains(t.Tool.Name, StringComparer.OrdinalIgnoreCase))
                        .ToList()
                    : allTools.ToList();

                // Remove subagent control tools to prevent recursion.
                filteredTools = filteredTools
                    .Where(t => !SubagentToolNames.Contains(t.Tool.Name))
                    .ToList();

                // The subagent's uplink: mid-run help requests to the parent and user.
                var notifyTool = new NotifyParentTool(task);
                var notifyFunction = AIFunctionFactory.Create(
                    typeof(NotifyParentTool).GetMethod(nameof(NotifyParentTool.Notify))!,
                    notifyTool,
                    new AIFunctionFactoryOptions { Name = "NotifyParent" });
                filteredTools.Add(new ToolRegistration(notifyFunction, null));

                // Reuse the same project/environment instructions as the main agent so
                // the subagent knows the OS, shell, and working directory.
                var role = string.IsNullOrWhiteSpace(task.Definition.Instructions)
                    ? DefaultInstructions
                    : task.Definition.Instructions;
                var instructions = AgentInstructions.Compose(_workingDirectory, role);

                // Tool traffic flows to two places: the session (persisted history and
                // display transcript) and the task (live events for UI observers).
                var guard = new ToolGuard();
                guard.AddObserver(new TaskTrafficObserver(task, session));

                engine = new AgentEngine(
                    chatClient,
                    session,
                    filteredTools,
                    onThinking: chunk =>
                    {
                        session.AppendThinking(chunk);
                        task.EmitThinkingDelta(chunk);
                    },
                    instructions: instructions,
                    onText: chunk => task.EmitTextDelta(chunk),
                    guard: guard);

                engine.ThinkingEffort = subagentModel.ThinkingEffort;
                engine.SupportedEfforts = subagentModel.ThinkingEfforts;
                engine.MaxTokens = subagentModel.MaxTokens;
                engine.MaxTurns = task.Definition.MaxTurns > 0 ? task.Definition.MaxTurns : null;

                // Run with steering: follow-up messages queued mid-run are delivered at
                // turn boundaries until the inbox drains, the budget is spent, or cancel.
                var outcome = await SubagentRunner.RunWithSteeringAsync(
                    task,
                    (message, turnCt) => RunEngineTurnAsync(engine!, message, turnCt),
                    ct);

                return outcome;
            }
            finally
            {
                // Best-effort persist so finished tasks can be resumed or audited.
                if (session is not null)
                    TrySaveSession(session, task);

                engine?.Dispose();
                (chatClient as IDisposable)?.Dispose();

                // Kills any background command the subagent left running.
                background.Dispose();
            }
        });
    }

    /// <summary>Runs one agent turn on the persistent engine and maps it to an outcome.</summary>
    private static async Task<SubagentRunOutcome> RunEngineTurnAsync(
        AgentEngine engine,
        string message,
        CancellationToken ct)
    {
        var turn = await engine.RunTurnAsync(message, ct);
        return new SubagentRunOutcome(
            turn.Text,
            turn.Turns,
            turn.ToolCalls,
            turn.Elapsed,
            turn.Cancelled)
        {
            LimitReached = turn.LimitReached,
        };
    }

    /// <summary>
    /// Seeds a resumed run from the source task's persisted session: model history for
    /// the LLM and display transcript for observers. Missing or unreadable sources are
    /// ignored — the run simply starts fresh.
    /// </summary>
    private void SeedFromPreviousRun(SessionManager session, SubagentTask task, string sourceId)
    {
        var loaded = GetSubagentStore().Load(sourceId, _config.CompressionThreshold, session.MaxContextTokens);
        if (loaded is null)
            return;

        session.Restore(
            loaded.OriginalHistory,
            loaded.CompressionSummary,
            loaded.CompactionThrough,
            loaded.CompressionCount);

        // Replay the previous display history, then the new instructions, so the resumed
        // task's transcript reads in chronological order.
        foreach (var entry in loaded.Transcript)
            task.AppendTranscript(entry);

        task.AppendTranscript(new TranscriptEvent(TranscriptEventKind.User, task.TaskDescription));
    }

    private void TrySaveSession(SessionManager session, SubagentTask task)
    {
        try
        {
            if (session.OriginalHistory.Count > 0)
                GetSubagentStore().Save(session, task.Id);
        }
        catch (Exception ex) when (ex is System.IO.IOException
            or System.UnauthorizedAccessException
            or System.Text.Json.JsonException)
        {
            // Persistence is best effort; a failed save must not fail the run.
        }
    }

    private SessionStore GetSubagentStore()
        => _subagentStore ??= new SessionStore(directory: SessionStore.SubagentDirectory(_workingDirectory));

    /// <summary>
    /// Resolves the model for a run with three-level priority: the per-run override
    /// (explicitly requested when the task was started) wins, then the definition's
    /// configured model, then the main session's default model. An unresolvable
    /// explicit reference fails the run with a clear message instead of silently
    /// falling back.
    /// </summary>
    internal (ModelEntry Model, ProviderConfig Provider) ResolveSubagentModel(
        SubagentDefinition definition,
        string? modelOverride)
    {
        if (!string.IsNullOrWhiteSpace(modelOverride))
        {
            var resolved = _config.ResolveModelWithProvider(modelOverride);
            if (resolved is not null)
                return (resolved.Value.Model, resolved.Value.Provider);

            throw new InvalidOperationException(
                $"Model '{modelOverride}' is not configured in any provider. " +
                $"Available models: {string.Join(", ", _config.GetAllModelRefs())}");
        }

        if (!string.IsNullOrWhiteSpace(definition.Model))
        {
            var resolved = _config.ResolveModelWithProvider(definition.Model);
            if (resolved is not null)
                return (resolved.Value.Model, resolved.Value.Provider);
        }

        // Inherit main model
        var mainResolved = _config.ResolveModelWithProvider(_config.DefaultModel);
        if (mainResolved is null)
            throw new InvalidOperationException("No valid default model configuration found.");

        return (mainResolved.Value.Model, mainResolved.Value.Provider);
    }

    /// <summary>
    /// Routes a subagent's tool traffic into its session (persisted display transcript)
    /// and its task (live events for UI observers).
    /// </summary>
    private sealed class TaskTrafficObserver : IToolObserver
    {
        private readonly SubagentTask _task;
        private readonly SessionManager _session;

        public TaskTrafficObserver(SubagentTask task, SessionManager session)
        {
            _task = task;
            _session = session;
        }

        public void OnCall(ToolCallInfo call)
        {
            _session.RecordToolCall(call);
            _task.EmitToolCall(call);
        }

        public void OnResult(ToolResultInfo result)
        {
            _session.RecordToolResult(result);
            _task.EmitToolResult(result);
        }
    }
}