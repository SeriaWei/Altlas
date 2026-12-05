using System.Runtime.InteropServices;
using System.Text;

namespace Altlas.Core;

/// <summary>
/// Builds a runtime environment block (OS, shell type, working directory) appended
/// to the agent's instructions, so the LLM knows which shell syntax to use with
/// ExecuteCommand (PowerShell vs bash) and when to reach for a background command.
/// </summary>
public static class EnvironmentInfoBuilder
{
    /// <summary>
    /// Builds the environment block for the given working directory.
    /// Never throws: unusable paths fall back to the raw input.
    /// </summary>
    public static string Build(string workingDirectory)
    {
        var isWindows = OperatingSystem.IsWindows();

        var sb = new StringBuilder();
        sb.AppendLine("## Runtime Environment (auto-generated)");
        sb.AppendLine();
        sb.AppendLine($"- OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($"- Shell: {(isWindows ? "PowerShell" : "bash")}");
        sb.AppendLine(isWindows
            ? "- Commands run in PowerShell. Use PowerShell syntax (Get-ChildItem, $env:VAR, |, -and, -not). Avoid bash syntax (ls, $VAR, &&, ;)."
            : "- Commands run in bash. Use bash syntax (ls, $VAR, &&, ;). PowerShell cmdlets are not available.");
        sb.AppendLine("- ExecuteCommand blocks the turn and is killed after 60s by default. For work that runs longer (builds, test suites, dev servers, watchers) use StartBackgroundCommand and read results with GetBackgroundCommandOutput.");
        sb.AppendLine($"- .NET runtime: {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"- Working directory: {GetFullPathSafe(workingDirectory)}");
        sb.AppendLine();

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Resolves a path without throwing on invalid input.
    /// </summary>
    private static string GetFullPathSafe(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (
            ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return string.IsNullOrWhiteSpace(path) ? Environment.CurrentDirectory : path;
        }
    }
}
