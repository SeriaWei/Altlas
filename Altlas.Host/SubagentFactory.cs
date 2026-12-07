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
    /// Builds the subagent runner. Each task gets an isolated session and engine
    /// using the subagent's configured model or inheriting the main model.
    /// </summary>
    public SubagentRunner BuildRunner()
    {
        return new SubagentRunner(async (definition, taskDescription, ct) =>
        {
            var (subagentModel, subagentProvider) = ResolveSubagentModel(definition);

            // Create isolated chat client and session for the subagent
            var chatClient = ChatClientFactory.CreateChatClient(subagentProvider, subagentModel);
            var session = new SessionManager(_config.CompressionThreshold, subagentModel.EffectiveMaxContextTokens);

            // Build tools for the subagent (filtered by AllowedTools if specified)
            var allTools = ToolRegistry.CreateTools(_workingDirectory, null);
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
