namespace Altlas.Core;

/// <summary>Result of the heuristic pre-execution check of a shell command.</summary>
/// <param name="RequiresConfirmation">True when the user should approve the command first.</param>
/// <param name="Reasons">Why confirmation is needed; empty when the command looks safe.</param>
public sealed record CommandSafetyResult(bool RequiresConfirmation, IReadOnlyList<string> Reasons)
{
    /// <summary>A command that needs no confirmation.</summary>
    public static CommandSafetyResult Safe { get; } = new(false, Array.Empty<string>());
}
