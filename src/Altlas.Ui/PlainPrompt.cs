namespace Altlas.Ui;

/// <summary>
/// Line input for redirected or non-interactive stdin: writes the prompt, then reads one
/// line with <see cref="Console.ReadLine"/>. Completion, pre-filled text and wake-ups do not apply.
/// </summary>
public sealed class PlainPrompt(TextWriter output) : IPrompt
{
    public LineRead Read(
        string prompt,
        Func<string, IEnumerable<string>>? complete = null,
        string? initialText = null,
        bool ignoreWake = false)
    {
        output.Write(prompt);
        output.Flush();

        var line = Console.ReadLine();
        output.WriteLine();

        return line is null
            ? new LineRead(LineReadStatus.Eof, string.Empty)
            : new LineRead(LineReadStatus.Submitted, line);
    }
}
