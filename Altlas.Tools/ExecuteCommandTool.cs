using System.Diagnostics;

using System.Text;
using Altlas.Core;

namespace Altlas.Tools;

/// <summary>
/// Executes a shell command and returns stdout/stderr.
/// </summary>
public sealed class ExecuteCommandTool : IToolFormatter
{
    private readonly string _workingDirectory;

    public ExecuteCommandTool(string workingDirectory)
    {
        _workingDirectory = workingDirectory;
    }

    public async Task<string> Execute(string command, int timeoutSeconds = 60)
    {
        var psi = new ProcessStartInfo
        {
            FileName = GetShell(),
            Arguments = GetShellArgs(command),
            WorkingDirectory = _workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = new Process { StartInfo = psi };
        process.Start();

        using var cts = new CancellationTokenSource(timeoutSeconds * 1000);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);

        await Task.WhenAll(stdoutTask, stderrTask);
        await process.WaitForExitAsync(cts.Token);

        var stdout = stdoutTask.Result;
        var stderr = stderrTask.Result;

        var result = $"[ExitCode: {process.ExitCode}]\n--- STDOUT ---\n{stdout}";
        if (!string.IsNullOrWhiteSpace(stderr))
            result += $"\n--- STDERR ---\n{stderr}";

        return result;
    }

    /// <inheritdoc/>
    public string FormatResult(object? result)
    {
        // Show the command output in a structured way:
        // exit code + stdout preview + stderr if present
        var str = result?.ToString() ?? "";
        var lines = str.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var exitCode = lines.FirstOrDefault(l => l.StartsWith("[ExitCode:")) ?? "[ExitCode: ?]";

        var stdoutLine = lines.FirstOrDefault(l => l.StartsWith("--- STDOUT ---"));
        var stderrLine = lines.FirstOrDefault(l => l.StartsWith("--- STDERR ---"));

        var sb = new StringBuilder();
        sb.AppendLine(exitCode);

        if (stdoutLine != null)
        {
            var stdoutIdx = Array.IndexOf(lines, stdoutLine);
            var stdoutLines = lines.Skip(stdoutIdx + 1).TakeWhile(l => !l.StartsWith("---"));
            sb.AppendLine("stdout: " + string.Join(" | ", stdoutLines.Take(5)));
            if (stdoutLines.Count() > 5) sb.AppendLine($"... (+{stdoutLines.Count() - 5} more lines)");
        }

        if (stderrLine != null)
        {
            var stderrIdx = Array.IndexOf(lines, stderrLine);
            var stderrLines = lines.Skip(stderrIdx + 1);
            sb.AppendLine("stderr: " + string.Join(" | ", stderrLines.Take(3)));
        }

        return sb.ToString().TrimEnd();
    }

    private static string GetShell() => OperatingSystem.IsWindows()
        ? "powershell.exe"
        : "/bin/bash";

    private static string GetShellArgs(string command) => OperatingSystem.IsWindows()
        ? $"-NoProfile -Command \"{command.Replace("\"", "'")}\""
        : $"-c \"{command}\"";
}
