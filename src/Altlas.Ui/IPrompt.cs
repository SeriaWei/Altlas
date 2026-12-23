namespace Altlas.Ui;

/// <summary>How an <see cref="IPrompt.Read"/> call ended.</summary>
public enum LineReadStatus
{
    /// <summary>Enter was pressed and the line was submitted.</summary>
    Submitted,

    /// <summary>Ctrl+C (or Escape) was pressed; no line was produced.</summary>
    Cancelled,

    /// <summary>End of input (Ctrl+D on an empty line, or redirected stdin exhausted).</summary>
    Eof,

    /// <summary>
    /// The wait was interrupted by the host (e.g. a background subagent finished) so the
    /// caller can process pending events. No line was produced.
    /// </summary>
    Interrupted,
}

/// <summary>Result of one edit session.</summary>
public readonly record struct LineRead(LineReadStatus Status, string Text);

/// <summary>
/// Footer shown below the input box: the working directory on its first row, then the
/// model/context summary on the left and a short key hint on the right.
/// </summary>
public sealed record PromptFooter(string WorkingDirectory, string Status, string Hint);

/// <summary>Reads a line of input with an optional completion source.</summary>
public interface IPrompt
{
    /// <summary>Reads one line. Returns <see cref="LineReadStatus.Eof"/> at end of input.</summary>
    /// <param name="prompt">Prompt text.</param>
    /// <param name="complete">Optional Tab-completion source, given the word under the cursor.</param>
    /// <param name="initialText">Pre-filled text (used for re-running the previous input).</param>
    /// <param name="ignoreWake">
    /// When true, the read is a modal prompt: background notifications do not interrupt it
    /// and it preempts the ordinary edit session so approval/question input always has priority.
    /// </param>
    LineRead Read(
        string prompt,
        Func<string, IEnumerable<string>>? complete = null,
        string? initialText = null,
        bool ignoreWake = false);

    /// <summary>
    /// Asks for a yes/no decision and returns the answer, or null when the host has no dedicated
    /// confirmation UI and the caller should fall back to <see cref="Read"/>.
    /// </summary>
    /// <param name="title">Short heading, usually the action that needs confirmation.</param>
    /// <param name="lines">Detail rows shown inside the confirmation UI.</param>
    /// <param name="defaultYes">True when "allow" should be the default choice.</param>
    bool? Confirm(string title, IReadOnlyList<string> lines, bool defaultYes = false) => null;
}
