using System.ComponentModel;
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

    [Description("Replace a 1-based, inclusive range of lines with new content.")]
    public Task<string> Patch(
        [Description("File path, relative to the working directory or absolute.")] string path,
        [Description("First line to replace (1-based).")] int startLine,
        [Description("Last line to replace (1-based, inclusive). Must be >= startLine.")] int endLine,
        [Description("Replacement lines separated by '\\n'. Other lines are kept.")] string newContent)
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
