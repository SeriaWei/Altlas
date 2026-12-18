using System.ComponentModel;
using System.Text;
using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Core.Subagents;

namespace Altlas.Tools;

/// <summary>
/// Shared state and helpers for the background subagent tools. Each action is its own
/// <see cref="ITool"/> so it owns its own model-facing name and display formatting.
/// </summary>
public abstract class SubagentToolBase : ToolBase
{
    /// <summary>Name of the built-in fallback subagent; also accepted as an explicit agent value.</summary>
    protected const string DefaultAgentName = "general-purpose";

    private readonly IReadOnlyDictionary<string, SubagentDefinition> _definitions;
    private readonly SubagentManager _manager;
    private readonly AppConfig? _config;

    protected SubagentToolBase(
        string name,
        string methodName,
        IReadOnlyDictionary<string, SubagentDefinition> definitions,
        SubagentManager manager,
        AppConfig? config)
        : base(name, methodName)
    {
        _definitions = definitions ?? throw new ArgumentNullException(nameof(definitions));
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        _config = config;
    }

    protected IReadOnlyDictionary<string, SubagentDefinition> Definitions => _definitions;

    protected SubagentManager Manager => _manager;

    /// <summary>
    /// Checks that a per-run model override exists in the configuration. Without config
    /// (tests) the check is skipped and the factory reports the error at run time.
    /// </summary>
    protected bool ModelIsConfigured(string model)
        => _config is null || _config.ResolveModel(model) is not null;

    protected string AvailableModels()
        => _config is null
            ? "(configuration unavailable)"
            : _config.GetAllModelRefs().Any()
                ? string.Join(", ", _config.GetAllModelRefs())
                : "(none configured)";

    /// <summary>
    /// Resolves the agent name to a definition. Models frequently pass "general-purpose"
    /// (the documented default) even when nothing is configured, so that name - and any
    /// unknown name - falls back to the built-in default instead of failing. An unknown
    /// name is reported through the returned warning instead of being silently ignored.
    /// </summary>
    protected (SubagentDefinition Definition, string? Warning) ResolveDefinition(string? agent)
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

    private static SubagentDefinition CreateDefaultDefinition() => new()
    {
        Name = DefaultAgentName,
        Description = "A general-purpose subagent for self-contained tasks.",
        Instructions = "You are a subagent. Complete the given task using the available tools. " +
                       "Return a concise final answer when done.",
        MaxTurns = SubagentRunner.DefaultMaxTurns,
        MaxResultChars = SubagentRunner.DefaultMaxResultChars,
    };

    protected static string Summarize(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
            return "(empty)";

        var flat = text.Replace("\r", string.Empty).Replace("\n", " ");
        return flat.Length > maxLength ? flat[..(maxLength - 1)] + "…" : flat;
    }

    /// <summary>
    /// Formats the result for console display: shows the one-line status header, or the
    /// full text for errors.
    /// </summary>
    protected static string FirstLineOrError(object? result)
    {
        var text = result as string ?? result?.ToString() ?? string.Empty;
        if (text.StartsWith("[ERROR]"))
            return text;

        var firstLine = text.Split('\n')[0];
        return firstLine.Length > 120 ? firstLine[..119] + "…" : firstLine;
    }
}

/// <summary>
/// Starts a background subagent task. Completion is push-based: the manager's
/// TaskCompleted event delivers the result to the main agent as a notification.
/// </summary>
public sealed class StartSubagentTool : SubagentToolBase
{
    public StartSubagentTool(
        IReadOnlyDictionary<string, SubagentDefinition> definitions,
        SubagentManager manager,
        AppConfig? config = null)
        : base("StartSubagent", nameof(Start), definitions, manager, config)
    {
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
            var taskId = Manager.Start(definition, task, modelOverride: model);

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

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args)
    {
        if (args.ShortText("task") is not { } preview)
            return ToolDisplay.Generic(args);

        var tags = new List<string>(2);
        if (args.Raw("agent") is { } agent)
            tags.Add(agent);
        if (args.Raw("model") is { } model)
            tags.Add(model);

        return tags.Count == 0 ? preview : $"{preview} [{string.Join("|", tags)}]";
    }

    /// <inheritdoc/>
    public override string FormatResult(object? result) => FirstLineOrError(result);
}

/// <summary>
/// Lists background subagent tasks, newest first, including live activity.
/// </summary>
public sealed class ListSubagentsTool : SubagentToolBase
{
    public ListSubagentsTool(
        IReadOnlyDictionary<string, SubagentDefinition> definitions,
        SubagentManager manager,
        AppConfig? config = null)
        : base("ListSubagents", nameof(List), definitions, manager, config)
    {
    }

    [Description("List background subagent tasks, newest first. Includes live activity for running tasks.")]
    public string List()
    {
        var tasks = Manager.List();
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

    /// <inheritdoc/>
    public override string FormatResult(object? result) => FirstLineOrError(result);
}

/// <summary>
/// Cancels a running subagent task by id.
/// </summary>
public sealed class CancelSubagentTool : SubagentToolBase
{
    public CancelSubagentTool(
        IReadOnlyDictionary<string, SubagentDefinition> definitions,
        SubagentManager manager,
        AppConfig? config = null)
        : base("CancelSubagent", nameof(Cancel), definitions, manager, config)
    {
    }

    [Description("Cancel a running subagent task by id.")]
    public string Cancel(
        [Description("Task id from StartSubagent.")] string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return "[ERROR] Task id cannot be empty.";

        if (Manager.Cancel(id))
            return $"[Cancelled: {id}] Cancellation requested.";

        return $"[ERROR] Task '{id}' not found or already completed.";
    }

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args) =>
        args.Raw("id") ?? ToolDisplay.Generic(args);

    /// <inheritdoc/>
    public override string FormatResult(object? result) => FirstLineOrError(result);
}

/// <summary>
/// Sends a follow-up instruction to a running subagent.
/// </summary>
public sealed class MessageSubagentTool : SubagentToolBase
{
    public MessageSubagentTool(
        IReadOnlyDictionary<string, SubagentDefinition> definitions,
        SubagentManager manager,
        AppConfig? config = null)
        : base("MessageSubagent", nameof(Message), definitions, manager, config)
    {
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

        var task = Manager.Get(id);
        if (task is null)
            return $"[ERROR] Task '{id}' not found.";

        if (task.IsTerminal)
            return $"[ERROR] Task '{id}' already {task.State.ToString().ToLowerInvariant()}; it can no longer be steered.";

        if (!Manager.SendMessage(id, message))
            return $"[ERROR] Could not queue the message for '{id}': it is finishing up or its " +
                   $"inbox is full ({SubagentTask.MaxInboxMessages} pending messages).";

        return $"[Queued: {id}] The message will be delivered after the subagent finishes its current turn.";
    }

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args) =>
        args.Raw("id") ?? ToolDisplay.Generic(args);

    /// <inheritdoc/>
    public override string FormatResult(object? result) => FirstLineOrError(result);
}

/// <summary>
/// Continues a finished subagent task with its full history plus new instructions.
/// </summary>
public sealed class ResumeSubagentTool : SubagentToolBase
{
    public ResumeSubagentTool(
        IReadOnlyDictionary<string, SubagentDefinition> definitions,
        SubagentManager manager,
        AppConfig? config = null)
        : base("ResumeSubagent", nameof(Resume), definitions, manager, config)
    {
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
            var newId = Manager.Resume(id, instructions);
            return $"[Resumed: {newId} | from {id}] The subagent continues with its previous history. " +
                   "The result will be delivered automatically when it finishes.";
        }
        catch (InvalidOperationException ex)
        {
            return $"[ERROR] {ex.Message}";
        }
    }

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args) =>
        args.Raw("id") ?? ToolDisplay.Generic(args);

    /// <inheritdoc/>
    public override string FormatResult(object? result) => FirstLineOrError(result);
}
