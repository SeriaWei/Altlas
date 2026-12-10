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
        sb.AppendLine("## Environment");
        sb.AppendLine();
        sb.AppendLine($"- OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($"- Shell: {(isWindows ? "PowerShell" : "bash")}");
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
