using System.ComponentModel;
using System.Text;
using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Core.Subagents;

namespace Altlas.Tools;

/// <summary>
/// Exposes background subagent delegation to the agent: the main agent calls
/// StartSubagent to launch a task in the background. Completion is push-based:
/// the manager's TaskCompleted event delivers the result to the main agent as a
/// system notification, so the main agent never polls.
/// </summary>
public sealed class RunSubagentTool : IToolFormatter
{
    private readonly IReadOnlyDictionary<string, SubagentDefinition> _definitions;
    private readonly SubagentManager _manager;
    private readonly AppConfig? _config;

    /// <summary>
    /// Creates the tool with a set of named subagent definitions and a manager.
    /// </summary>
    /// <param name="definitions">Named subagent definitions available for delegation.</param>
    /// <param name="manager">The manager that tracks background subagent tasks.</param>
    /// <param name="config">Optional configuration used to validate per-run model overrides.</param>
    public RunSubagentTool(
        IReadOnlyDictionary<string, SubagentDefinition> definitions,
        SubagentManager manager,
        AppConfig? config = null)
    {
        _definitions = definitions ?? throw new ArgumentNullException(nameof(definitions));
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        _config = config;
    }

    [Description("Start a subagent in the background. Do not poll; the result arrives automatically.")]
    public string Start(
        [Description("Self-contained task, including goal and relevant files.")] string task,
        [Description("Subagent name. Omit for the default.")] string? agent = null,
        [Description(
            "Explicit model for THIS run, format \"provider:model\" (e.g. \"openai:gpt-4o\"). " +
            "Highest priority: overrides the subagent definition's model and the main model. " +
            "Omit to inherit the definition's model, or the main model if the definition has none.")] string? model = null)
    {
        if (string.IsNullOrWhiteSpace(task))
            return "[ERROR] Task cannot be empty.";

        if (!string.IsNullOrWhiteSpace(model) && !ModelIsConfigured(model))
            return $"[ERROR] Model '{model}' is not configured in any provider. Available: {AvailableModels()}";

        var (definition, warning) = ResolveDefinition(agent);

        try
        {
            var taskId = _manager.Start(definition, task, modelOverride: model);

            var sb = new StringBuilder();
            sb.AppendLine($"[Started: {taskId} | agent: {definition.Name}"
                         + (string.IsNullOrWhiteSpace(model) ? string.Empty : $" | model: {model}")
                         + "]");
            sb.AppendLine($"Task: {Summarize(task, 120)}");
            if (warning is not null)
                sb.AppendLine($"[Warning] {warning}");
            sb.AppendLine("The subagent is running in the background. Its result will be delivered automatically when it finishes - do not poll for it.");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return $"[ERROR] Failed to start subagent: {ex.Message}";
        }
    }

    /// <summary>
    /// Checks that a per-run model override exists in the configuration. Without config
    /// (tests) the check is skipped and the factory reports the error at run time.
    /// </summary>
    private bool ModelIsConfigured(string model)
        => _config is null || _config.ResolveModel(model) is not null;

    private string AvailableModels()
        => _config is null
            ? "(configuration unavailable)"
            : _config.GetAllModelRefs().Any()
                ? string.Join(", ", _config.GetAllModelRefs())
                : "(none configured)";

    [Description("List background subagent tasks, newest first. Includes live activity for running tasks.")]
    public string List()
    {
        var tasks = _manager.List();
        if (tasks.Count == 0)
            return "No background subagent tasks.";

        var sb = new StringBuilder();
        sb.AppendLine($"Background subagent tasks ({tasks.Count}):");
        sb.AppendLine();

        foreach (var task in tasks)
        {
            sb.AppendLine($"  [{task.Id}] {task.State} | agent: {task.Definition.Name} | elapsed: {task.Elapsed.TotalSeconds:0.#}s | turns: {task.TurnsUsed}");
            sb.AppendLine($"      Task: {Summarize(task.TaskDescription, 80)}");

            if (task.State is SubagentState.Queued or SubagentState.Running)
            {
                if (task.Activity is { } activity)
                    sb.AppendLine($"      Now: {Summarize(activity, 80)}");

                if (task.QueuedSteeringCount > 0)
                    sb.AppendLine($"      Queued follow-ups: {task.QueuedSteeringCount}");
            }

            if (task.State == SubagentState.Completed && task.Result is { } result)
            {
                sb.AppendLine($"      Result: {Summarize(result.Result, 100)}");
            }
            else if (task.State == SubagentState.Failed && task.Error is { } error)
            {
                sb.AppendLine($"      Error: {Summarize(error, 100)}");
            }
            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    [Description("Cancel a running subagent task by id.")]
    public string Cancel(
        [Description("Task id from StartSubagent.")] string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return "[ERROR] Task id cannot be empty.";

        if (_manager.Cancel(id))
            return $"[Cancelled: {id}] Cancellation requested.";

        return $"[ERROR] Task '{id}' not found or already completed.";
    }

    [Description(
        "Send a follow-up instruction to a RUNNING subagent. It is delivered after the " +
        "subagent finishes its current turn (which can be several tool calls away), so it can " +
        "steer, correct, or extend the task in flight. " +
        "Use this instead of cancelling and restarting when the subagent only needs adjustment.")]
    public string Message(
        [Description("Task id from StartSubagent.")] string id,
        [Description("The instruction, correction, or additional context to send.")] string message)
    {
        if (string.IsNullOrWhiteSpace(id))
            return "[ERROR] Task id cannot be empty.";

        if (string.IsNullOrWhiteSpace(message))
            return "[ERROR] Message cannot be empty.";

        var task = _manager.Get(id);
        if (task is null)
            return $"[ERROR] Task '{id}' not found.";

        if (task.IsTerminal)
            return $"[ERROR] Task '{id}' already {task.State.ToString().ToLowerInvariant()}; it can no longer be steered.";

        if (!_manager.SendMessage(id, message))
            return $"[ERROR] Could not queue the message for '{id}': it is finishing up or its " +
                   $"inbox is full ({SubagentTask.MaxInboxMessages} pending messages).";

        return $"[Queued: {id}] The message will be delivered after the subagent finishes its current turn.";
    }

    [Description(
        "Continue a FINISHED subagent task (completed, failed, or cancelled) with its full history " +
        "plus new instructions. The continued run reuses the original subagent definition and its " +
        "persisted session, so it remembers what it did. Returns the new task id.")]
    public string Resume(
        [Description("Task id of the finished subagent to continue.")] string id,
        [Description("New instructions for the continued run.")] string instructions)
    {
        if (string.IsNullOrWhiteSpace(id))
            return "[ERROR] Task id cannot be empty.";

        if (string.IsNullOrWhiteSpace(instructions))
            return "[ERROR] Instructions cannot be empty.";

        try
        {
            var newId = _manager.Resume(id, instructions);
            return $"[Resumed: {newId} | from {id}] The subagent continues with its previous history. " +
                   "The result will be delivered automatically when it finishes.";
        }
        catch (InvalidOperationException ex)
        {
            return $"[ERROR] {ex.Message}";
        }
    }

    /// <summary>
    /// Resolves the agent name to a definition. Models frequently pass "general-purpose"
    /// (the documented default) even when nothing is configured, so that name - and any
    /// unknown name - falls back to the built-in default instead of failing. An unknown
    /// name is reported through the returned warning instead of being silently ignored.
    /// </summary>
    private (SubagentDefinition Definition, string? Warning) ResolveDefinition(string? agent)
    {
        if (string.IsNullOrWhiteSpace(agent))
        {
            // Default: first configured definition, or the built-in general-purpose fallback.
            return (_definitions.Values.FirstOrDefault() ?? CreateDefaultDefinition(), null);
        }

        var name = agent.Trim();

        if (_definitions.TryGetValue(name, out var def))
            return (def, null);

        // "general-purpose" is the documented default. If it is not configured, use the
        // built-in definition rather than silently running an unrelated specialist.
        if (string.Equals(name, DefaultAgentName, StringComparison.OrdinalIgnoreCase))
            return (CreateDefaultDefinition(), null);

        var available = _definitions.Count == 0
            ? "none configured"
            : string.Join(", ", _definitions.Keys);
        return (CreateDefaultDefinition(),
            $"Unknown subagent '{agent}'; using '{DefaultAgentName}'. Available: {available}.");
    }

    /// <summary>Name of the built-in fallback subagent; also accepted as an explicit agent value.</summary>
    private const string DefaultAgentName = "general-purpose";

    private static SubagentDefinition CreateDefaultDefinition() => new()
    {
        Name = DefaultAgentName,
        Description = "A general-purpose subagent for self-contained tasks.",
        Instructions = "You are a subagent. Complete the given task using the available tools. " +
                       "Return a concise final answer when done.",
        MaxTurns = SubagentRunner.DefaultMaxTurns,
        MaxResultChars = SubagentRunner.DefaultMaxResultChars,
    };

    private static string Summarize(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
            return "(empty)";

        var flat = text.Replace("\r", string.Empty).Replace("\n", " ");
        return flat.Length > maxLength ? flat[..(maxLength - 1)] + "…" : flat;
    }

    /// <summary>
    /// Formats the result for console display: shows a one-line status header.
    /// </summary>
    public string FormatResult(object? result)
    {
        var text = result as string ?? result?.ToString() ?? string.Empty;
        if (text.StartsWith("[ERROR]"))
            return text;

        // Extract the status line for display.
        var firstLine = text.Split('\n')[0];
        return firstLine.Length > 120 ? firstLine[..119] + "…" : firstLine;
    }
}