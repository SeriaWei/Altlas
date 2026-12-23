using System.ComponentModel;
using Altlas.Core;
using Altlas.Core.Subagents;

namespace Altlas.Tools;

/// <summary>
/// The subagent's channel to the parent agent and user mid-run. When a subagent is
/// blocked, needs a decision, or has important intermediate findings, it calls Notify;
/// the message is routed to the manager, which surfaces it to the front ends and the
/// main agent. Replies arrive as steering instructions after the subagent finishes its
/// current turn. Only subagents get this tool — the main agent steers with MessageSubagent.
/// </summary>
public sealed class NotifyParentTool : ToolBase
{
    private readonly SubagentTask _task;

    /// <summary>
    /// Creates the tool bound to the running task whose subagent may call it.
    /// </summary>
    public NotifyParentTool(SubagentTask task) : base("NotifyParent", nameof(Notify))
    {
        _task = task ?? throw new ArgumentNullException(nameof(task));
    }

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args) =>
        args.ShortText("message") ?? ToolDisplay.Generic(args);

    [Description(
        "Send a message to the parent agent and the user while you are still working. " +
        "Use ONLY when you are blocked, need a decision, or have important intermediate " +
        "findings the parent must act on. Do not use for routine progress updates. " +
        "Replies arrive as follow-up instructions after you finish your current turn.")]
    public string Notify(
        [Description("What you need: the question, the blocking issue, or the finding. Be specific.")] string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return "[ERROR] Message cannot be empty.";

        if (_task.IsTerminal)
            return "[ERROR] This subagent has already finished; its notification channel is closed.";

        if (!_task.RequestHelp(message))
            return "[ERROR] Notification not delivered: the per-task limit was reached or the task is unavailable.";

        return "[Delivered] The parent agent and user have been notified. " +
               "If they reply, the message will reach you after your current turn finishes.";
    }
}