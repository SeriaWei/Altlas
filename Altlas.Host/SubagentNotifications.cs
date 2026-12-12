using System.Text;
using Altlas.Core.Subagents;

namespace Altlas.Host;

/// <summary>
/// Formats background-subagent completions for both front ends. Keeping this in the
/// host layer ensures the CLI and GUI notify the model and the user identically.
/// </summary>
public static class SubagentNotifications
{
    /// <summary>One-line status shown to the user when a task finishes.</summary>
    public static string FormatCompletionLine(SubagentTask task) => task.State switch
    {
        SubagentState.Completed when task.Result is { } r =>
            $"Subagent {task.Id} ({task.Definition.Name}) finished: " +
            $"{r.Turns} turn(s), {r.ToolCalls} tool call(s), {r.Elapsed.TotalSeconds:0.#}s" +
            (r.LimitReached ? " (turn limit reached)" : ""),
        SubagentState.Failed =>
            $"Subagent {task.Id} ({task.Definition.Name}) failed: {Summarize(task.Error, 120)}",
        SubagentState.Cancelled =>
            $"Subagent {task.Id} ({task.Definition.Name}) was cancelled",
        _ =>
            $"Subagent {task.Id} ({task.Definition.Name}) is {task.State}",
    };

    /// <summary>One-line status shown to the user when a subagent asks for help.</summary>
    public static string FormatHelpLine(SubagentTask task, string message) =>
        $"Subagent {task.Id} ({task.Definition.Name}) needs input: {Summarize(message, 120)}";

    /// <summary>
    /// Builds the system message handed to the main agent's model when a subagent asks
    /// for help mid-run. Tells the model it can reply with MessageSubagent.
    /// </summary>
    public static string BuildHelpMessage(SubagentTask task, string message)
    {
        var sb = new StringBuilder();
        sb.Append("[System notification] Background subagent ").Append(task.Id)
          .Append(" (").Append(task.Definition.Name).Append(") needs input before it can continue.\n\n");
        sb.Append("Task: ").Append(Summarize(task.TaskDescription, 200)).Append('\n');
        sb.Append("The subagent says:\n").Append(message.Trim()).Append('\n');
        sb.Append("\nReply with MessageSubagent (delivered after it finishes its current turn), ");
        sb.Append("or CancelSubagent / ResumeSubagent as appropriate.");
        return sb.ToString();
    }

    /// <summary>
    /// Builds the system message handed to the main agent's model describing completed
    /// subagents. Results are the payload the agent needs; failures/cancellations are
    /// summarized.
    /// </summary>
    public static string BuildMessage(IReadOnlyList<SubagentTask> tasks)
    {
        var sb = new StringBuilder();
        sb.Append("[System notification] The following background subagent task(s) finished. ");
        sb.Append("Use their results to continue.\n\n");

        foreach (var task in tasks)
        {
            sb.Append("### ").Append(task.Id).Append(" (").Append(task.Definition.Name).Append(") - ")
              .Append(task.State).Append('\n');

            switch (task.State)
            {
                case SubagentState.Completed when task.Result is { } result:
                    sb.Append("Task: ").Append(Summarize(task.TaskDescription, 200)).Append('\n');
                    if (result.LimitReached)
                        sb.Append("Note: stopped at the configured turn limit.\n");
                    sb.Append(result.Truncated ? "Result (truncated):\n" : "Result:\n")
                      .Append(result.Result).Append('\n');
                    break;

                case SubagentState.Failed:
                    sb.Append("Error: ").Append(task.Error).Append('\n');
                    break;

                case SubagentState.Cancelled when task.Result is { } partial
                                                 && !string.IsNullOrWhiteSpace(partial.Result):
                    sb.Append("The task was cancelled before completion. Partial result:\n")
                      .Append(partial.Result).Append('\n');
                    break;

                case SubagentState.Cancelled:
                    sb.Append("The task was cancelled before it produced a result.\n");
                    break;
            }

            sb.Append('\n');
        }

        return sb.ToString().TrimEnd();
    }

    private static string Summarize(string? text, int max)
    {
        if (string.IsNullOrEmpty(text))
            return "(none)";

        var flat = text.Replace("\r", string.Empty).Replace("\n", " ");
        return flat.Length > max ? flat[..(max - 1)] + "…" : flat;
    }
}
