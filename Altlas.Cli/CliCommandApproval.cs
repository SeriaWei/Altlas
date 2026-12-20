using Altlas.Core;
using Altlas.Ui;

namespace Altlas.Cli;

/// <summary>
/// Console implementation of <see cref="ICommandApproval"/>: prints why a command needs
/// confirmation and waits for a y/N answer on the same line editor the REPL uses.
/// </summary>
public sealed class CliCommandApproval : ICommandApproval
{
    private readonly IRenderer _renderer;
    private readonly LineEditor _editor;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public CliCommandApproval(IRenderer renderer, LineEditor editor)
    {
        _renderer = renderer;
        _editor = editor;
    }

    public async Task<CommandApprovalResult> RequestAsync(
        CommandApprovalRequest request,
        CancellationToken ct = default)
    {
        if (!_editor.Interactive)
        {
            _renderer.Warn(
                $"{request.ToolName} requires confirmation, but standard input is not interactive; " +
                "the command was blocked.");
            return CommandApprovalResult.Deny(
                "Standard input is not interactive, so the command cannot be confirmed.");
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // The tool spinner must not draw over the prompt line while the user answers;
            // without this it alternates with the input row and the prompt flickers.
            using var promptScope = _renderer.BeginPrompt();

            _renderer.Warn($"{request.ToolName} needs confirmation before it runs:");
            _renderer.WriteLine($"    Command: {Truncate(request.Command, 1000)}");
            _renderer.WriteLine($"    Working directory: {request.WorkingDirectory}");
            _renderer.WriteLine("    Why:");
            foreach (var reason in request.Reasons)
                _renderer.WriteLine($"      - {reason}");

            var read = _editor.Read("  Allow this command? [y/N] ", ignoreWake: true);
            if (read.Status != LineReadStatus.Submitted)
                return CommandApprovalResult.Deny("Confirmation was cancelled.");

            var answer = read.Text.Trim();
            if (answer.Equals("y", StringComparison.OrdinalIgnoreCase) ||
                answer.Equals("yes", StringComparison.OrdinalIgnoreCase))
            {
                _renderer.Info("Command approved.");
                return CommandApprovalResult.Allow;
            }

            return CommandApprovalResult.Deny("The user denied the command.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string Truncate(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text!.Length <= maxChars)
            return text ?? string.Empty;

        return string.Concat(text.AsSpan(0, maxChars), $"… (+{text.Length - maxChars} chars)");
    }
}
