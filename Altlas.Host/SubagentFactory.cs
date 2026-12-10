using System.Diagnostics;
using Microsoft.Extensions.AI;
using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Core.Subagents;
using Altlas.Tools;

namespace Altlas.Host;

/// <summary>
/// Builds subagent definitions and the runner that executes them.
/// Extracted from AgentRuntime to keep runtime composition focused.
/// </summary>
public sealed class SubagentFactory
{
    private const string DefaultInstructions =
        "You are a subagent. Complete the given task using the available tools. " +
        "Return a concise final answer when done.";

    /// <summary>
    /// Tools that would let a subagent spawn more subagents. They are always removed
    /// so delegation cannot recurse without bound.
    /// </summary>
    private static readonly HashSet<string> SubagentToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "StartSubagent",
        "GetSubagentResult",
        "ListSubagents",
        "CancelSubagent",
    };

    private readonly AppConfig _config;
    private readonly string _workingDirectory;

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
        return new SubagentRunner(async (definition, taskDescription, ct) =>
        {
            var (subagentModel, subagentProvider) = ResolveSubagentModel(definition);

            IChatClient? chatClient = null;
            AgentEngine? engine = null;
            var background = new BackgroundCommandManager(_workingDirectory);

            try
            {
                chatClient = ChatClientFactory.CreateChatClient(subagentProvider, subagentModel);
                var session = new SessionManager(
                    _config.CompressionThreshold,
                    subagentModel.EffectiveMaxContextTokens);

                // Build tools for the subagent (filtered by AllowedTools if specified).
                var allTools = ToolRegistry.CreateTools(_workingDirectory, background);
                var filteredTools = definition.AllowedTools is { Count: > 0 }
                    ? allTools
                        .Where(t => definition.AllowedTools.Contains(t.Tool.Name, StringComparer.OrdinalIgnoreCase))
                        .ToList()
                    : allTools;

                // Remove subagent tools to prevent recursion.
                filteredTools = filteredTools
                    .Where(t => !SubagentToolNames.Contains(t.Tool.Name))
                    .ToList();

                // Reuse the same project/environment instructions as the main agent so
                // the subagent knows the OS, shell, and working directory.
                var role = string.IsNullOrWhiteSpace(definition.Instructions)
                    ? DefaultInstructions
                    : definition.Instructions;
                var instructions = AgentInstructions.Compose(_workingDirectory, role);

                engine = new AgentEngine(
                    chatClient,
                    session,
                    filteredTools,
                    instructions: instructions);

                engine.ThinkingEffort = subagentModel.ThinkingEffort;
                engine.SupportedEfforts = subagentModel.ThinkingEfforts;
                engine.MaxTokens = subagentModel.MaxTokens;
                engine.MaxTurns = definition.MaxTurns > 0 ? definition.MaxTurns : null;

                var sw = Stopwatch.StartNew();
                var turn = await engine.RunTurnAsync(taskDescription, ct);
                sw.Stop();

                return new SubagentRunOutcome(
                    turn.Text,
                    turn.Turns,
                    turn.ToolCalls,
                    sw.Elapsed,
                    turn.Cancelled)
                {
                    LimitReached = turn.LimitReached,
                };
            }
            finally
            {
                engine?.Dispose();
                (chatClient as IDisposable)?.Dispose();

                // Kills any background command the subagent left running.
                background.Dispose();
            }
        });
    }

    private (ModelEntry Model, ProviderConfig Provider) ResolveSubagentModel(SubagentDefinition definition)
    {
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
}
