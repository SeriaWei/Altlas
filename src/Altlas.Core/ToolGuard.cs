using Microsoft.Extensions.AI;
using Altlas.Core.Logging;

namespace Altlas.Core;

/// <summary>
/// Everything that happens around a tool invocation but is not logging: file snapshots
/// for <c>/undo</c>, command-confirmation checks for shell tools, and notifying observers
/// (the UI and the session history).
///
/// File tools run without asking for confirmation; <see cref="FileSnapshotStore"/> is what
/// makes a turn reversible with <c>/undo</c>. Shell commands flagged by the heuristic
/// sandbox pause for <see cref="ICommandApproval"/>.
/// </summary>
public sealed class ToolGuard
{
    private readonly FileSnapshotStore? _snapshots;
    private readonly Func<string, string>? _pathResolver;
    private readonly WorkspaceContext? _workspace;
    private readonly List<IToolObserver> _observers = new();

    public ToolGuard(
        FileSnapshotStore? snapshots = null,
        Func<string, string>? pathResolver = null,
        WorkspaceContext? workspace = null,
        ICommandApproval? commandApproval = null)
    {
        _snapshots = snapshots;
        _pathResolver = pathResolver;
        _workspace = workspace;
        CommandApproval = commandApproval;
    }

    /// <summary>
    /// Asks the user to approve shell commands that the heuristic sandbox flags. When
    /// null, a flagged command is denied instead of running unconfirmed.
    /// </summary>
    public ICommandApproval? CommandApproval { get; set; }

    /// <summary>Registers an observer (the UI shows it, the engine records it).</summary>
    /// <remarks>
    /// Registration is idempotent per instance. Callers rebuild the engine repeatedly
    /// (model switch, new session, AGENTS.md reload) while reusing one guard and one
    /// recorder; without this check each rebuild would notify the recorder again and
    /// duplicate every tool result in the session history.
    /// </remarks>
    public ToolGuard AddObserver(IToolObserver observer)
    {
        if (observer is not null && !_observers.Contains(observer))
            _observers.Add(observer);

        return this;
    }

    /// <summary>
    /// Runs before a tool invocation: notifies observers, asks the user to confirm shell
    /// commands that the heuristic sandbox flags, and snapshots the files the call is
    /// about to touch so <c>/undo</c> can restore them. The display
    /// <paramref name="summary"/> is supplied by the tool's own call formatting.
    /// </summary>
    /// <returns>
    /// Null when the invocation may proceed; otherwise the <c>[ERROR]</c> result text to
    /// return to the model without running the tool.
    /// </returns>
    public async Task<string?> BeforeInvokeAsync(
        ITool tool,
        string summary,
        AIFunctionArguments? arguments,
        CancellationToken ct = default)
    {
        var dictionary = ToDictionary(arguments);
        var toolName = tool.Name;

        // Tool traffic is the thing that most often goes wrong, so the request is logged at
        // Debug level with full arguments — the summary is truncated for display.
        Log.Debug("tool", "{0} <- {1}", toolName, DescribeArguments(dictionary));

        foreach (var observer in _observers)
            observer.OnCall(new ToolCallInfo(toolName, summary, dictionary, tool.Capabilities));

        var denial = await CheckCommandAsync(tool, dictionary, ct);
        if (denial is not null)
            return denial;

        if (_snapshots is not null && tool.Capabilities.MutatesFiles)
        {
            foreach (var path in ToolArguments.ExtractPaths(arguments))
            {
                var resolved = Resolve(path);
                _snapshots.Capture(resolved);
                Log.Debug("tool", "{0} snapshot captured for /undo: {1}", toolName, resolved);
            }
        }

        return null;
    }

    /// <summary>
    /// Checks shell-command tools against the heuristic sandbox and asks for user
    /// confirmation when the command may write or delete outside the workspace.
    /// </summary>
    private async Task<string?> CheckCommandAsync(
        ITool tool,
        IReadOnlyDictionary<string, object?> dictionary,
        CancellationToken ct)
    {
        if (_workspace is null)
            return null;

        // The tool owns its safety policy: non-command tools return null, and a command
        // tool runs the heuristic over its own arguments. Core no longer has to know which
        // tools take a "command" parameter or how to analyze it.
        var check = tool.AnalyzeCommand(dictionary, _workspace);
        if (check is null || !check.RequiresConfirmation)
            return null;

        var toolName = tool.Name;

        if (!dictionary.TryGetValue("command", out var raw) ||
            ToolArguments.AsString(raw) is not { Length: > 0 } command)
        {
            return null;
        }

        var request = new CommandApprovalRequest(
            toolName,
            command,
            _workspace.CurrentDirectory,
            check.Reasons);

        var approval = CommandApproval;
        var reason = approval is null
            ? "Interactive confirmation is not available for this command."
            : null;

        if (approval is not null)
        {
            try
            {
                var decision = await approval.RequestAsync(request, ct);
                if (decision.Approved)
                {
                    Log.Info("sandbox",
                        $"User approved {toolName}: {LogFormatter.OneLine(Truncate(command, 300))} | " +
                        $"reasons: {string.Join(" ", check.Reasons)}");
                    return null;
                }

                reason = decision.Reason ?? "The user denied the command.";
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Warning("sandbox", $"Confirmation prompt failed: {ex.Message}");
                reason = $"Confirmation could not be completed: {ex.Message}";
            }
        }

        Log.Warning("sandbox",
            $"Blocked {toolName}: {LogFormatter.OneLine(Truncate(command, 300))} | " +
            $"reasons: {string.Join(" ", check.Reasons)} | {reason}");

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"[ERROR] Command was not approved: {reason}");
        sb.AppendLine($"Working directory: {_workspace.CurrentDirectory}");
        sb.AppendLine("Why confirmation was required:");
        foreach (var item in check.Reasons)
            sb.AppendLine($"  - {item}");
        sb.Append($"Command: {Truncate(command, 1000)}");
        return sb.ToString();
    }

    /// <summary>Notifies observers that a tool finished.</summary>
    public void AfterInvoke(
        string toolName,
        string summary,
        string rawResult,
        TimeSpan elapsed,
        ToolOutcome outcome,
        ToolCapabilities? capabilities = null)
    {
        if (outcome == ToolOutcome.Error)
        {
            Log.Warning("tool",
                "{0} failed after {1}: {2}",
                toolName,
                FormatElapsed(elapsed),
                LogFormatter.OneLine(Truncate(rawResult, 1000)));
        }
        else
        {
            // Successful tools may deliberately blank the display (ReadFile/WriteFile do), so
            // the log falls back to the raw result — an empty "-> " tells a reader nothing.
            var shown = string.IsNullOrWhiteSpace(summary) ? rawResult : summary;

            Log.Debug("tool",
                "{0} -> {1} after {2} ({3} chars)",
                toolName,
                LogFormatter.OneLine(Truncate(shown, 400)),
                FormatElapsed(elapsed),
                rawResult.Length.ToString("N0"));
        }

        foreach (var observer in _observers)
            observer.OnResult(new ToolResultInfo(toolName, summary, rawResult, elapsed, outcome, capabilities));
    }

    /// <summary>
    /// Full argument rendering for the log: every key and its value, newline-collapsed and
    /// capped so one entry stays one line without hiding a large payload entirely.
    /// </summary>
    internal static string DescribeArguments(IReadOnlyDictionary<string, object?>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
            return "(no arguments)";

        const int maxValueChars = 2_000;
        var parts = new List<string>(arguments.Count);

        foreach (var (key, value) in arguments)
        {
            var text = ToolArguments.AsString(value) ?? "null";
            parts.Add($"{key}={LogFormatter.OneLine(Truncate(text, maxValueChars))}");
        }

        return string.Join(", ", parts);
    }

    private static string Truncate(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text!.Length <= maxChars)
            return text ?? string.Empty;

        return string.Concat(text.AsSpan(0, maxChars), $"… (+{text.Length - maxChars} chars)");
    }

    private static string FormatElapsed(TimeSpan elapsed) =>
        elapsed.TotalMilliseconds < 1000
            ? $"{elapsed.TotalMilliseconds:0}ms"
            : $"{elapsed.TotalSeconds:0.#}s";

    private string Resolve(string path)
    {
        if (System.IO.Path.IsPathRooted(path))
            return path;

        return _pathResolver is null
            ? System.IO.Path.GetFullPath(path)
            : _pathResolver(path);
    }

    internal static IReadOnlyDictionary<string, object?> ToDictionary(AIFunctionArguments? arguments)
    {
        if (arguments is null || arguments.Count == 0)
            return new Dictionary<string, object?>();

        var result = new Dictionary<string, object?>(arguments.Count, StringComparer.Ordinal);
        foreach (var (key, value) in arguments)
            result[key] = value;

        return result;
    }

    /// <summary>Renders a result for display, collapsing newlines.</summary>
    internal static string SummarizeResult(object? result) => ToolDisplay.SummarizeResult(result);
}