using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.AI;
using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Core.Logging;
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
        // A subagent shares the workspace context; letting it move the directory would
        // silently relocate the main agent's tools too.
        "SwitchWorkingDirectory",
        // Interactive questions are for the main agent; a subagent reports to its parent
        // through NotifyParent instead of prompting the user directly.
        "AskQuestion",
        // The plan belongs to the user-facing conversation. A subagent has no panel to fill,
        // so its todo edits would only add noise to the transcript.
        "TodoWrite",
        "TodoAdd",
        "TodoUpdate",
        "TodoList",
        "TodoRemove",
        "TodoClear",
    };

    private readonly AppConfig _config;
    private readonly WorkspaceContext _workspace;
    private SessionStore? _subagentStore;

    /// <summary>Shared local MCP tools made available to each subagent's whitelist.</summary>
    public IReadOnlyList<ITool> McpTools { get; set; } = Array.Empty<ITool>();

    public SubagentFactory(AppConfig config, WorkspaceContext workspace)
    {
        _config = config;
        _workspace = workspace;
    }

    public SubagentFactory(AppConfig config, string workingDirectory)
        : this(config, new WorkspaceContext(workingDirectory)) { }

    /// <summary>
    /// Invoked before each rate-limit retry of a subagent's model so the front end can
    /// show the wait. May fire on a worker thread.
    /// </summary>
    public Action<RetryInfo>? OnRetry { get; set; }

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
    /// Builds the instruction block that tells the main agent which subagents exist and
    /// what each one is good at. Without it the <c>agent</c> parameter of StartSubagent is
    /// a blind guess, so configured descriptions would never reach the model.
    /// </summary>
    public string BuildDelegationInstructions()
    {
        var definitions = BuildDefinitions();
        var sb = new StringBuilder();
        sb.AppendLine("## Subagents");
        sb.AppendLine(
            "You can delegate self-contained tasks to a background subagent with the StartSubagent tool. " +
            "Results are pushed back automatically; do not poll for them.");

        if (definitions.Count == 0)
        {
            sb.AppendLine(
                "No specialist subagents are configured. Omit `agent` (or pass `general-purpose`) " +
                "to use the built-in general-purpose subagent.");
            return sb.ToString().TrimEnd();
        }

        sb.AppendLine("Available subagents:");
        foreach (var definition in definitions.Values)
        {
            var description = string.IsNullOrWhiteSpace(definition.Description)
                ? "(no description)"
                : definition.Description.Trim().Replace('\r', ' ').Replace('\n', ' ');

            sb.Append("- ").Append(definition.Name).Append(": ").AppendLine(description);
        }

        sb.AppendLine(
            "Omit `agent` to use the first configured subagent, or pass one of the names above to pick a specialist.");
        return sb.ToString().TrimEnd();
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

            // A subagent runs on a worker thread with its own session and engine, so without
            // this line a bad delegation looks like a silently missing result.
            Log.Info("subagent",
                $"{task.Id} ({task.Definition.Name}) started | model {subagentModel.Id}, " +
                $"tools allowed: {(task.Definition.AllowedTools is { Count: > 0 } ? string.Join(",", task.Definition.AllowedTools) : "all")}, " +
                $"max turns {task.Definition.MaxTurns}, timeout {task.Definition.TimeoutSeconds}s" +
                (task.ResumeSourceId is { } resumed ? $", resuming from '{resumed}'" : string.Empty) +
                $"\n  task: {LogFormatter.OneLine(Truncate(task.TaskDescription, 500))}");

            IChatClient? chatClient = null;
            AgentEngine? engine = null;
            SessionManager? session = null;
            var background = new BackgroundCommandManager(_workspace);

            try
            {
                chatClient = ChatClientFactory.CreateChatClient(
                    subagentProvider,
                    subagentModel,
                    _config.EffectiveRateLimitMaxRetries,
                    _config.EffectiveRateLimitBaseDelay,
                    OnRetry);
                session = new SessionManager(
                    _config.CompressionThreshold,
                    subagentModel.EffectiveMaxContextTokens,
                    modelId: subagentModel.Id);

                // A resumed run continues from the source task's persisted history.
                if (task.ResumeSourceId is { } sourceId)
                    SeedFromPreviousRun(session, task, sourceId, subagentModel.Id);

                // Build tools for the subagent (filtered by AllowedTools if specified).
                var allTools = ToolRegistry.CreateTools(_workspace, background)
                    .Concat(McpTools)
                    .ToList();
                var filteredTools = task.Definition.AllowedTools is { Count: > 0 }
                    ? allTools
                        .Where(t => task.Definition.AllowedTools.Contains(t.Name, StringComparer.OrdinalIgnoreCase))
                        .ToList()
                    : allTools.ToList();

                // Remove subagent control tools to prevent recursion.
                filteredTools = filteredTools
                    .Where(t => !SubagentToolNames.Contains(t.Name))
                    .ToList();

                // The subagent's uplink: mid-run help requests to the parent and user.
                filteredTools.Add(new NotifyParentTool(task));

                // Reuse the same project/environment instructions as the main agent so
                // the subagent knows the OS, shell, and working directory.
                var role = string.IsNullOrWhiteSpace(task.Definition.Instructions)
                    ? DefaultInstructions
                    : task.Definition.Instructions;
                var instructions = AgentInstructions.Compose(_workspace.CurrentDirectory, role);

                // Tool traffic flows to two places: the session (persisted history and
                // display transcript) and the task (live events for UI observers).
                // Subagents share the workspace: the heuristic sandbox still checks their
                // commands, but there is no interactive prompt on a background worker, so a
                // flagged command is denied with an explanatory error instead of prompting.
                var guard = new ToolGuard(workspace: _workspace);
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
                    guard: guard,
                    extraReasoningFields: subagentProvider.Compat?.ReasoningFields,
                    supportsReasoningSummary: string.Equals(
                        subagentProvider.Api, "openai-responses", StringComparison.OrdinalIgnoreCase),
                    emptyReplyMaxRetries: _config.EffectiveRateLimitMaxRetries,
                    emptyReplyBaseDelay: _config.EffectiveRateLimitBaseDelay,
                    onRetry: OnRetry);

                engine.ThinkingEffort = subagentModel.ThinkingEffort;
                engine.SupportedEfforts = subagentModel.ThinkingEfforts;
                engine.MaxTokens = subagentModel.MaxTokens;

                // Run with steering: follow-up messages queued mid-run are delivered at
                // turn boundaries until the inbox drains, the budget is spent, or cancel.
                // The runner hands each turn its remaining share of MaxTurns so steering
                // cannot reset the budget.
                var outcome = await SubagentRunner.RunWithSteeringAsync(
                    task,
                    (message, remainingTurns, turnCt) =>
                        RunEngineTurnAsync(engine!, message, remainingTurns, turnCt),
                    ct);

                Log.Info("subagent",
                    $"{task.Id} finished: {outcome.Turns} turn(s), {outcome.ToolCalls} tool call(s), " +
                    $"{outcome.Elapsed.TotalSeconds:0.#}s, {outcome.Text?.Length ?? 0} result character(s)" +
                    (outcome.Cancelled ? " [cancelled]" : string.Empty) +
                    (outcome.LimitReached ? " [turn limit reached]" : string.Empty));

                return outcome;
            }
            catch (Exception ex)
            {
                Log.Error("subagent", $"{task.Id} ({task.Definition.Name}) failed", ex);
                throw;
            }
            finally
            {
                // Best-effort persist so finished tasks can be resumed or audited.
                if (session is not null)
                    TrySaveSession(session, task);

                // The engine holds no disposable resources of its own; its chat client is
                // released right below.
                (chatClient as IDisposable)?.Dispose();

                // Kills any background command the subagent left running.
                background.Dispose();
            }
        });
    }

    /// <summary>Truncates text for a log line.</summary>
    private static string Truncate(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text!.Length <= maxChars)
            return text ?? string.Empty;

        return string.Concat(text.AsSpan(0, maxChars), $"… (+{text.Length - maxChars} chars)");
    }

    /// <summary>Runs one agent turn on the persistent engine and maps it to an outcome.</summary>
    private static async Task<SubagentRunOutcome> RunEngineTurnAsync(
        AgentEngine engine,
        string message,
        int remainingTurns,
        CancellationToken ct)
    {
        // Remaining turns covers the whole run, including earlier steering turns.
        engine.MaxTurns = remainingTurns == int.MaxValue ? null : Math.Max(1, remainingTurns);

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
    /// the LLM and display transcript for observers. When the source is missing or
    /// unreadable the run starts fresh and says so in the transcript, rather than
    /// silently pretending it has the original history.
    /// </summary>
    private void SeedFromPreviousRun(
        SessionManager session,
        SubagentTask task,
        string sourceId,
        string? modelId)
    {
        // The loaded session is only used as a data source; the counter is never read
        // from it. Pass the model that actually drives this run (which may differ from
        // the definition's when a ModelOverride was supplied).
        var loaded = GetSubagentStore().Load(
            sourceId,
            _config.CompressionThreshold,
            session.MaxContextTokens,
            modelId);
        if (loaded is null)
        {
            // Do not pretend the run has history it does not have.
            task.AppendTranscript(new TranscriptEvent(
                TranscriptEventKind.System,
                $"[warning] previous session '{sourceId}' could not be loaded; " +
                "this run starts without the original history."));
            return;
        }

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
            {
                GetSubagentStore().Save(session, task.Id);
                Log.Debug("subagent", $"{task.Id} session persisted");
            }
        }
        catch (Exception ex)
        {
            // Persistence is best effort; a failed save must not fail the run.
            Log.Warning("subagent", $"{task.Id}: session could not be persisted", ex);
        }
    }

    private SessionStore GetSubagentStore()
        => _subagentStore ??= new SessionStore(directory: SessionStore.SubagentDirectory(_workspace.BaseWorkspace));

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