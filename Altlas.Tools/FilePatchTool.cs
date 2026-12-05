using Altlas.Core;

namespace Altlas.Tools;

/// <summary>
/// Patches a file by replacing a range of lines with new content.
/// Line numbers are 1-based.
/// </summary>
public sealed class FilePatchTool : IToolFormatter
{
    private readonly string _workingDirectory;

    public FilePatchTool(string workingDirectory)
    {
        _workingDirectory = workingDirectory;
    }

    /// <summary>
    /// Replaces lines [startLine..endLine] (inclusive, 1-based) with newContent.
    /// Lines outside the range are preserved.
    /// </summary>
    /// <param name="path">File path (relative to working directory or absolute).</param>
    /// <param name="startLine">1-based start line number (inclusive).</param>
    /// <param name="endLine">1-based end line number (inclusive). Must be >= startLine.</param>
    /// <param name="newContent">The new content to replace the range with.</param>
    public Task<string> Patch(
        string path,
        int startLine,
        int endLine,
        string newContent)
    {
        var fullPath = Path.IsPathRooted(path)
            ? path
            : Path.Combine(_workingDirectory, path);

        if (!File.Exists(fullPath))
            return Task.FromResult($"[ERROR] File not found: {fullPath}");

        if (startLine < 1 || endLine < startLine)
            return Task.FromResult($"[ERROR] Invalid line range: start={startLine}, end={endLine}");

        var lines = File.ReadAllLines(fullPath);
        var totalLines = lines.Length;

        if (endLine > totalLines)
            return Task.FromResult($"[ERROR] End line {endLine} exceeds file length ({totalLines} lines)");

        var before = lines.Take(startLine - 1).ToList();
        var after = lines.Skip(endLine).ToList();
        var newLines = newContent.Split('\n');

        var result = before.Concat(newLines).Concat(after).ToArray();
        File.WriteAllLines(fullPath, result);

        return Task.FromResult(
            $"[OK] Replaced lines {startLine}-{endLine} ({endLine - startLine + 1} lines) " +
            $"with {newLines.Length} lines in {fullPath}. New total: {result.Length} lines");
    }

    /// <inheritdoc/>
    public string FormatResult(object? result)
    {
        // Always show: the user needs to know what was patched
        return result?.ToString() ?? "";
    }
}
