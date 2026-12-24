using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Altlas.Core;
using Altlas.Core.Logging;

namespace Altlas.Tools;

/// <summary>
/// Executes a shell command and returns stdout/stderr.
///
/// Robustness notes:
/// - Windows commands are passed with <c>-EncodedCommand</c> so quotes inside the command
///   never get mangled by shell quoting rules.
/// - A timeout or cancellation kills the whole process tree and returns an error string
///   instead of throwing, so the agent turn survives and the model can adapt.
/// </summary>
public sealed class ExecuteCommandTool : ToolBase
{
    /// <summary>Maximum characters of output handed back to the model.</summary>
    private const int MaxOutputChars = 32_000;

    private readonly WorkspaceContext _workspace;

    public ExecuteCommandTool(WorkspaceContext workspace) : base("ExecuteCommand", nameof(Execute))
    {
        _workspace = workspace;
    }

    public ExecuteCommandTool(string workingDirectory) : this(new WorkspaceContext(workingDirectory)) { }

    public override ToolCapabilities Capabilities { get; } = new() { RunsCommand = true };

    public override CommandSafetyResult? AnalyzeCommand(
        IReadOnlyDictionary<string, object?> arguments,
        WorkspaceContext workspace)
    {
        var command = ToolArguments.AsString(
            arguments.TryGetValue("command", out var raw) ? raw : null);
        return string.IsNullOrWhiteSpace(command)
            ? null
            : CommandSafetyAnalyzer.Analyze(command, workspace);
    }

    [Description("Run a shell command and return stdout/stderr.")]
    public async Task<string> Execute(
        [Description("Command to run (PowerShell on Windows, bash elsewhere). Use StartBackgroundCommand for long-running work.")] string command,
        [Description("Seconds before kill. Default: 60; <=0 disables.")] int timeoutSeconds = 60,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command))
            return "[ERROR] Empty command.";

        var directory = ResolveDirectory();
        Log.Debug("shell", "Executing in {0}: {1}", directory, LogFormatter.OneLine(TruncateForLog(command, 1000)));

        var psi = new ProcessStartInfo
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        ConfigureShell(psi, command);

        using var process = new Process { StartInfo = psi };
        var stopwatch = Stopwatch.StartNew();

        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Error("shell", $"Failed to start the shell '{psi.FileName}': {command}", ex);
            return $"[ERROR] Failed to start shell ({psi.FileName}): {ex.Message}";
        }

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        var outTask = PumpAsync(process.StandardOutput, stdout);
        var errTask = PumpAsync(process.StandardError, stderr);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeoutSeconds > 0)
            cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        var timedOut = false;

        try
        {
            await process.WaitForExitAsync(cts.Token);
            await Task.WhenAll(outTask, errTask);
        }
        catch (OperationCanceledException)
        {
            // An outer cancellation (Ctrl+C) must propagate so the turn ends;
            // only the timeout is converted into a tool error result.
            if (ct.IsCancellationRequested)
            {
                Log.Info("shell",
                    "Cancelled after {0}s: {1}",
                    stopwatch.Elapsed.TotalSeconds.ToString("0.#"),
                    LogFormatter.OneLine(TruncateForLog(command, 300)));

                Kill(process);
                throw;
            }

            timedOut = true;
            Log.Warning("shell",
                $"Timed out after {timeoutSeconds}s and was terminated: " +
                LogFormatter.OneLine(TruncateForLog(command, 300)));

            Kill(process);
            await Task.WhenAll(
                outTask.WaitAsync(TimeSpan.FromMilliseconds(250)),
                errTask.WaitAsync(TimeSpan.FromMilliseconds(250)));
        }

        var exitCode = SafeExitCode(process);
        var result = BuildResult(exitCode, stdout.ToString(), stderr.ToString(), timedOut, timeoutSeconds);

        // A non-zero exit is a normal outcome for the model but the first thing to check when
        // a run misbehaves, so it is logged as a warning with both streams.
        if (timedOut || exitCode != 0)
        {
            Log.Warning("shell",
                $"Exit code {exitCode} after {stopwatch.Elapsed.TotalSeconds:0.#}s: " +
                $"{LogFormatter.OneLine(TruncateForLog(command, 300))} | " +
                $"stdout: {LogFormatter.OneLine(TruncateForLog(stdout.ToString(), 500))} | " +
                $"stderr: {LogFormatter.OneLine(TruncateForLog(stderr.ToString(), 500))}");
        }
        else
        {
            Log.Debug("shell",
                "Exit code 0 after {0}s: {1}",
                stopwatch.Elapsed.TotalSeconds.ToString("0.#"),
                LogFormatter.OneLine(TruncateForLog(command, 300)));
        }

        process.Dispose();
        return result;
    }

    /// <summary>Truncates text for a log line, marking that it was cut.</summary>
    private static string TruncateForLog(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text!.Length <= maxChars)
            return text ?? string.Empty;

        return string.Concat(text.AsSpan(0, maxChars), $"… (+{text.Length - maxChars} chars)");
    }

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args) =>
        args.ShortText("command") ?? ToolDisplay.Generic(args);

    /// <inheritdoc/>
    public override string FormatResult(object? result)
    {
        // One console line: exit code, then a preview of stdout, then stderr if any.
        var text = result?.ToString() ?? string.Empty;
        if (text.StartsWith("[ERROR]", StringComparison.Ordinal))
            return text;

        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var exitLine = lines.FirstOrDefault(l => l.StartsWith("[ExitCode:", StringComparison.Ordinal)) ?? "[ExitCode: ?]";
        var exitCode = exitLine.Length > 11 && exitLine.EndsWith(']')
            ? exitLine[10..^1].Trim()
            : "?";

        var stdout = JoinSection(lines, "--- STDOUT ---", "--- STDERR ---");
        var stderr = JoinSection(lines, "--- STDERR ---", null);

        var sb = new StringBuilder();
        sb.Append($"[ExitCode: {exitCode}]");

        if (!string.IsNullOrEmpty(stdout))
            sb.Append(' ').Append(stdout);

        if (!string.IsNullOrEmpty(stderr))
            sb.Append(" | stderr: ").Append(stderr);

        if (string.IsNullOrEmpty(stdout) && string.IsNullOrEmpty(stderr))
            sb.Append(" (no output)");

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

    private static string BuildResult(int exitCode, string stdout, string stderr, bool timedOut, int timeoutSeconds)
    {
        if (timedOut)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"[ERROR] Command timed out after {timeoutSeconds}s and was terminated.");

            if (!string.IsNullOrWhiteSpace(stdout))
                sb.AppendLine($"--- STDOUT (partial) ---\n{Truncate(stdout)}");

            if (!string.IsNullOrWhiteSpace(stderr))
                sb.AppendLine($"--- STDERR (partial) ---\n{Truncate(stderr)}");

            sb.Append("Shorten the command, raise timeoutSeconds, or use StartBackgroundCommand for long-running work.");
            return sb.ToString();
        }

        var result = new StringBuilder();
        result.AppendLine($"[ExitCode: {exitCode}]");
        result.Append("--- STDOUT ---\n").Append(Truncate(stdout));

        if (!string.IsNullOrWhiteSpace(stderr))
            result.Append("\n--- STDERR ---\n").Append(Truncate(stderr));

        return result.ToString();
    }

    private static string Truncate(string value) =>
        value.Length <= MaxOutputChars ? value : value[..MaxOutputChars] + "\n... [output truncated]";

    private static async Task PumpAsync(StreamReader reader, StringBuilder sink)
    {
        try
        {
            char[] buffer = new char[4096];
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory())) > 0)
            {
                lock (sink)
                {
                    if (sink.Length < MaxOutputChars * 2)
                        sink.Append(buffer, 0, read);
                }
            }
        }
        catch (IOException)
        {
            // A closed pipe mid-read is not an error for the caller.
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
        catch (NotSupportedException)
        {
            // Platform without tree-kill support; the direct kill below still applies.
            try
            {
                if (!process.HasExited)
                    process.Kill();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception)
        {
        }
    }

    private static int SafeExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : -1;
        }
        catch (InvalidOperationException)
        {
            return -1;
        }
    }

    private string ResolveDirectory()
    {
        try
        {
            var directory = _workspace.CurrentDirectory;
            return System.IO.Directory.Exists(directory)
                ? System.IO.Path.GetFullPath(directory)
                : Environment.CurrentDirectory;
        }
        catch (ArgumentException)
        {
            return Environment.CurrentDirectory;
        }
    }

    private static void ConfigureShell(ProcessStartInfo psi, string command) =>
        ShellConfiguration.Configure(psi, command);
}