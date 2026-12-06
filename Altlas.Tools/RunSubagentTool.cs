using System.Text;
using Altlas.Core;
using Altlas.Core.Subagents;

namespace Altlas.Tools;

/// <summary>
/// Exposes background subagent delegation to the agent: the main agent calls
/// StartSubagent to launch a task in the background. Completion is push-based:
/// the manager's TaskCompleted event delivers the result to the main agent as a
/// system notification, so the main agent never polls. GetSubagentResult exists
/// only to recover a result that was somehow missed.
/// </summary>
public sealed class RunSubagentTool : IToolFormatter
{
    private readonly IReadOnlyDictionary<string, SubagentDefinition> _definitions;
    private readonly SubagentManager _manager;

    /// <summary>
    /// Creates the tool with a set of named subagent definitions and a manager.
    /// </summary>
    /// <param name="definitions">Named subagent definitions available for delegation.</param>
    /// <param name="manager">The manager that tracks background subagent tasks.</param>
    public RunSubagentTool(
        IReadOnlyDictionary<string, SubagentDefinition> definitions,
        SubagentManager manager)
    {
        _definitions = definitions ?? throw new ArgumentNullException(nameof(definitions));
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
    }

    /// <summary>
    /// Starts a subagent task in the background. Returns immediately with a task id.
    /// The result is delivered automatically when the task finishes; no polling needed.
    /// </summary>
    /// <param name="task">The task for the subagent to complete. Be specific and self-contained.</param>
    /// <param name="agent">
    /// Name of a configured subagent to use. Omit (or pass "general-purpose") for the built-in
    /// default. Unknown names fall back to the default instead of failing, so a wrong guess
    /// never blocks the task.
    /// </param>
    public string Start(
        string task,
        string? agent = null)
    {
        if (string.IsNullOrWhiteSpace(task))
            return "[ERROR] Task cannot be empty.";

        var definition = ResolveDefinition(agent);
        if (definition is null)
        {
            var available = _definitions.Count == 0
                ? "none configured"
                : string.Join(", ", _definitions.Keys);
            return $"[ERROR] Subagent '{agent}' not found. Available: {available}";
        }

        try
        {
            var taskId = _manager.Start(definition, task);

            var sb = new StringBuilder();
            sb.AppendLine($"[Started: {taskId} | agent: {definition.Name}]");
            sb.AppendLine($"Task: {Summarize(task, 120)}");
            sb.AppendLine("The subagent is running in the background. Its result will be delivered automatically when it finishes - do not poll for it.");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return $"[ERROR] Failed to start subagent: {ex.Message}";
        }
    }

    /// <summary>
    /// Gets the current state and result of a background subagent task.
    /// Returns immediately - never blocks. Normally unnecessary because results are
    /// delivered automatically; kept for recovering a missed result.
    /// </summary>
    /// <param name="id">The task id returned by StartSubagent.</param>
    public string GetResult(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return "[ERROR] Task id cannot be empty.";

        var task = _manager.Get(id);
        if (task is null)
            return $"[ERROR] Task '{id}' not found.";

        return FormatTaskState(task);
    }

    /// <summary>
    /// Lists all background subagent tasks, newest first.
    /// </summary>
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
            sb.AppendLine($"  [{task.Id}] {task.State} | agent: {task.Definition.Name} | elapsed: {task.Elapsed.TotalSeconds:0.#}s");
            sb.AppendLine($"      Task: {Summarize(task.TaskDescription, 80)}");
            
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

    /// <summary>
    /// Cancels a running background subagent task.
    /// </summary>
    /// <param name="id">The task id.</param>
    public string Cancel(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return "[ERROR] Task id cannot be empty.";

        if (_manager.Cancel(id))
            return $"[Cancelled: {id}] Cancellation requested.";

        return $"[ERROR] Task '{id}' not found or already completed.";
    }

    /// <summary>
    /// Resolves the agent name to a definition. Models frequently pass "general-purpose" (the
    /// documented default) even when nothing is configured, so that name - and any unknown name -
    /// falls back to the built-in default instead of failing. Only a configured name that exists
    /// is used as-is; a miss is reported through <see cref="Start"/> only when it cannot fall back.
    /// </summary>
    private SubagentDefinition? ResolveDefinition(string? agent)
    {
        if (string.IsNullOrWhiteSpace(agent) ||
            string.Equals(agent.Trim(), DefaultAgentName, StringComparison.OrdinalIgnoreCase))
        {
            // Default: first configured definition, or the built-in general-purpose fallback.
            return _definitions.Values.FirstOrDefault()
                ?? CreateDefaultDefinition();
        }

        return _definitions.TryGetValue(agent, out var def) ? def : CreateDefaultDefinition();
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

    private static string FormatTaskState(SubagentTask task)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[Task: {task.Id} | State: {task.State} | Agent: {task.Definition.Name}]");
        sb.AppendLine($"Elapsed: {task.Elapsed.TotalSeconds:0.#}s");
        sb.AppendLine();

        switch (task.State)
        {
            case SubagentState.Queued:
                sb.AppendLine("Task is queued and waiting to start.");
                break;

            case SubagentState.Running:
                sb.AppendLine("Task is currently running. Its result will be delivered automatically when it finishes - do not poll.");
                break;

            case SubagentState.Completed when task.Result is { } result:
                sb.AppendLine($"Completed in {result.Turns} turn(s), {result.ToolCalls} tool call(s).");
                sb.AppendLine();
                sb.Append(result.Result);
                if (result.Truncated)
                    sb.AppendLine().AppendLine("[Result was truncated]");
                break;

            case SubagentState.Failed:
                sb.AppendLine($"Failed: {task.Error}");
                break;

            case SubagentState.Cancelled:
                sb.AppendLine("Task was cancelled.");
                break;
        }

        return sb.ToString();
    }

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