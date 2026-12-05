using System.Diagnostics;
using System.Text;
using Altlas.Core;

namespace Altlas.Tools;

/// <summary>
/// Exposes background command execution to the agent: start a long-running command
/// without blocking the turn, then poll its output, list running tasks, or kill one.
///
/// The heavy lifting (process lifetime, output pumping, tree-kill) lives in
/// <see cref="BackgroundCommandManager"/>; this class is the tool-facing surface.
/// Every result starts with a bracketed status line so the console renderer can show
/// one scannable line per call.
/// </summary>
public sealed class BackgroundCommandTool : IToolFormatter
{
    /// <summary>Maximum characters of output handed back to the model in one poll.</summary>
    private const int MaxOutputChars = 32_000;

    /// <summary>Upper bound on how long a single poll may block waiting for exit.</summary>
    private const int MaxWaitSeconds = 300;

    private readonly BackgroundCommandManager _manager;
    private int _sequence;

    public BackgroundCommandTool(BackgroundCommandManager manager)
    {
        _manager = manager;
    }

    /// <summary>
    /// Starts a command in the background so long-running work (builds, tests, dev
    /// servers) does not block the conversation. Returns immediately with a task id;
    /// use GetBackgroundCommandOutput to read results later.
    /// </summary>
    /// <param name="command">Shell command to run in the background.</param>
    public string StartBackground(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return "[ERROR] Empty command.";

        var id = NextId();
        BackgroundCommand handle;
        try
        {
            handle = _manager.Start(command, id);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return $"[ERROR] Failed to start background command: {ex.Message}";
        }

        var sb = new StringBuilder();
        sb.AppendLine($"[Started: {id} | pid {SafePid(handle.Process)}] {Summarize(command, 120)}");
        sb.AppendLine($"Working directory: {handle.WorkingDirectory}");
        sb.AppendLine("The command is running in the background. Use GetBackgroundCommandOutput with this id to check progress.");
        return sb.ToString();
    }

    /// <summary>
    /// Reads the current state and accumulated output of a background command.
    /// </summary>
    /// <param name="id">The task id returned by StartBackground.</param>
    /// <param name="tail">Only return the last N characters of output (0 returns everything, up to the cap).</param>
    /// <param name="waitSeconds">Block up to this many seconds for the command to exit, returning as soon as it does.</param>
    /// <param name="ct">Propagated from the agent run; cancelling ends the wait early.</param>
    public async Task<string> Output(
        string id,
        int tail = 0,
        int waitSeconds = 0,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return "[ERROR] Missing task id.";

        var command = _manager.Find(id);
        if (command is null)
            return $"[ERROR] No background command with id '{id}'. Use ListBackgroundCommands to see tracked tasks.";

        if (waitSeconds > 0 && command.IsRunning)
        {
            try
            {
                await _manager.WaitForExitAsync(
                    id,
                    TimeSpan.FromSeconds(Math.Min(waitSeconds, MaxWaitSeconds)),
                    ct);
            }
            catch (OperationCanceledException)
            {
                // A cancelled turn ends the wait but never kills the task: background
                // work is expected to outlive the turn that started it.
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine($"[{Describe(command)}] {Summarize(command.Command, 120)}");

        AppendSection(sb, "STDOUT", command.Stdout, tail);
        if (!string.IsNullOrEmpty(command.Stderr))
            AppendSection(sb, "STDERR", command.Stderr, tail);

        if (string.IsNullOrEmpty(command.Stdout) && string.IsNullOrEmpty(command.Stderr))
            sb.Append("(no output yet)");

        return sb.ToString();
    }

    /// <summary>
    /// Lists all tracked background commands, newest first.
    /// </summary>
    public string List()
    {
        var all = _manager.All;
        if (all.Count == 0)
            return "[No background commands.]";

        var sb = new StringBuilder();
        sb.AppendLine($"[Background commands: {all.Count}]");
        foreach (var command in all)
        {
            sb.AppendLine($"- {command.Id} [{DescribeState(command)} | {FormatElapsed(command.ElapsedSeconds)}] {Summarize(command.Command)}");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Kills a running background command (its whole process tree).
    /// </summary>
    /// <param name="id">The task id returned by StartBackground.</param>
    public string Kill(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return "[ERROR] Missing task id.";

        var killed = _manager.Kill(id);
        return killed
            ? $"[Killed: {id}] The command's process tree was terminated."
            : $"[ERROR] No running background command with id '{id}' (already finished or unknown).";
    }

    /// <summary>Discards finished tasks from tracking. Running tasks are untouched.</summary>
    public string Cleanup()
    {
        var before = _manager.All.Count;
        _manager.CleanupCompleted();
        var removed = before - _manager.All.Count;
        var result = $"[OK] Removed {removed} finished task(s) from tracking; running tasks were left alone.";
        return result;
    }

    private string NextId() => $"cmd-{Interlocked.Increment(ref _sequence):000}";

    /// <summary>One-line status used in every result header.</summary>
    private static string Describe(BackgroundCommand command) =>
        $"Task: {command.Id} | {DescribeState(command)} | elapsed: {FormatElapsed(command.ElapsedSeconds)}";

    /// <summary>State token alone: <c>running</c>, <c>killed</c>, or <c>exit 0</c>.</summary>
    private static string DescribeState(BackgroundCommand command) =>
        command.State switch
        {
            BackgroundCommandState.Running => "running",
            BackgroundCommandState.Killed => "killed",
            _ => $"exit {command.ExitCode}",
        };

    private static string FormatElapsed(double seconds) =>
        seconds < 60 ? $"{seconds:F1}s" : $"{seconds / 60:F1}m";

    private void AppendSection(StringBuilder sb, string title, string text, int tail)
    {
        if (string.IsNullOrEmpty(text))
            return;

        var body = tail > 0 && text.Length > tail
            ? text[^tail..]
            : text;

        if (body.Length > MaxOutputChars)
            body = body[^MaxOutputChars..];

        sb.AppendLine($"--- {title} ---");
        sb.AppendLine(body);
    }

    private static string Summarize(string command, int max = 80)
    {
        var single = command.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return single.Length <= max ? single : single[..(max - 3)] + "...";
    }

    private static string SafePid(Process process)
    {
        try { return process.HasExited ? "(exited)" : process.Id.ToString(); }
        catch (InvalidOperationException) { return "?"; }
    }

    /// <inheritdoc/>
    public string FormatResult(object? result)
    {
        // One console line: the bracketed status header, then whatever the call is about.
        var text = result?.ToString() ?? string.Empty;
        if (text.StartsWith("[ERROR]", StringComparison.Ordinal))
            return text;

        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var header = lines.FirstOrDefault(l => l.StartsWith("[", StringComparison.Ordinal)) ?? string.Empty;
        var command = lines.FirstOrDefault(l => l.StartsWith("Command:", StringComparison.Ordinal));
        var entries = lines.Where(l => l.StartsWith("- ", StringComparison.Ordinal)).ToList();

        var sb = new StringBuilder(header);

        if (entries.Count > 0)
        {
            // ListBackgroundCommands: one line per task, capped so it stays scannable.
            const int max = 3;
            sb.Append(' ').AppendJoin(" | ", entries.Select(e => e[2..]).Take(max));
            if (entries.Count > max)
                sb.Append($" (+{entries.Count - max} more)");

            return sb.ToString();
        }

        if (command is not null)
            sb.Append(' ').Append(command["Command:".Length..].Trim());

        var stdout = JoinSection(lines, "--- STDOUT ---", "--- STDERR ---");
        var stderr = JoinSection(lines, "--- STDERR ---", null);

        if (!string.IsNullOrEmpty(stdout))
            sb.Append(' ').Append(stdout);

        if (!string.IsNullOrEmpty(stderr))
            sb.Append(" | stderr: ").Append(stderr);

        if (string.IsNullOrEmpty(stdout) && string.IsNullOrEmpty(stderr) &&
            text.Contains("(no output yet)", StringComparison.Ordinal))
        {
            sb.Append(" (no output)");
        }

        return sb.ToString();
    }

    private static string JoinSection(List<string> lines, string startMarker, string? endMarker)
    {
        var start = lines.IndexOf(startMarker);
        if (start < 0)
            return string.Empty;

        var end = endMarker is null ? lines.Count : lines.IndexOf(endMarker, start + 1);
        if (end < 0)
            end = lines.Count;

        var body = lines.Skip(start + 1).Take(end - start - 1)
            .Where(l => l.Length > 0)
            .ToList();

        if (body.Count == 0)
            return string.Empty;

        const int max = 3;
        var preview = string.Join(" | ", body.Take(max));
        preview = preview.Length > 200 ? preview[..199] + "…" : preview;

        return body.Count > max
            ? $"{preview} (+{body.Count - max} more lines)"
            : preview;
    }
}