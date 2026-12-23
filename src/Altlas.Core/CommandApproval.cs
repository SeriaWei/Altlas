namespace Altlas.Core;

/// <summary>
/// A command invocation that the heuristic sandbox flagged as potentially touching files
/// outside the working directory (or otherwise dangerous) and that needs the user's
/// explicit approval before it runs.
/// </summary>
/// <param name="ToolName">Tool that is about to execute the command.</param>
/// <param name="Command">The exact command text.</param>
/// <param name="WorkingDirectory">Directory the command will run in.</param>
/// <param name="Reasons">Human-readable reasons why confirmation is needed.</param>
public sealed record CommandApprovalRequest(
    string ToolName,
    string Command,
    string WorkingDirectory,
    IReadOnlyList<string> Reasons);

/// <summary>Outcome of asking the user about a flagged command.</summary>
/// <param name="Approved">True when the command may run.</param>
/// <param name="Reason">Optional explanation shown to the model when denied.</param>
public sealed record CommandApprovalResult(bool Approved, string? Reason = null)
{
    /// <summary>Approved without a note.</summary>
    public static CommandApprovalResult Allow { get; } = new(true);

    /// <summary>Denied, with an optional reason.</summary>
    public static CommandApprovalResult Deny(string? reason = null) => new(false, reason);
}

/// <summary>
/// Asks the user to approve a command that the sandbox flagged. Implementations live in
/// the frontends (console prompt, GUI dialog); the core only knows how to ask.
/// </summary>
public interface ICommandApproval
{
    Task<CommandApprovalResult> RequestAsync(CommandApprovalRequest request, CancellationToken ct = default);
}
