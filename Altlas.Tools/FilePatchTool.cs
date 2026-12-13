using System.ComponentModel;
using Altlas.Core;

namespace Altlas.Tools;

/// <summary>
/// Patches a file by replacing a range of lines with new content.
/// Line numbers are 1-based.
/// </summary>
/// <remarks>
/// For rewriting whole known ranges of lines (e.g., a complete function body).
/// <see cref="EditFileTool"/> is preferred for smaller edits: it matches by
/// content and is immune to line-number drift, while this tool's line numbers
/// must reflect the current file state.
/// </remarks>
public sealed class FilePatchTool : IToolFormatter
{
    private readonly string _workingDirectory;

    public FilePatchTool(string workingDirectory)
    {
        _workingDirectory = workingDirectory;
    }

    [Description("Replace a 1-based, inclusive range of lines with new content - for rewriting a whole known block of lines (e.g., a full function). Prefer EditFile for smaller edits; line numbers must reflect the current file and drift after any insertion or deletion.")]
    public Task<string> Patch(
        [Description("File path, relative to the working directory or absolute.")] string path,
        [Description("First line to replace (1-based).")] int startLine,
        [Description("Last line to replace (1-based, inclusive). Must be >= startLine.")] int endLine,
        [Description("Replacement lines separated by '\\n' (CRLF is also accepted). Other lines are kept.")] string newContent)
    {
        var fullPath = Path.IsPathRooted(path)
            ? path
            : Path.Combine(_workingDirectory, path);

        if (!File.Exists(fullPath))
            return Task.FromResult($"[ERROR] File not found: {fullPath}");

        if (startLine < 1 || endLine < startLine)
            return Task.FromResult($"[ERROR] Invalid line range: start={startLine}, end={endLine}");

        string original;
        string[] lines;
        try
        {
            original = File.ReadAllText(fullPath);
            lines = File.ReadAllLines(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Task.FromResult($"[ERROR] Failed to read {fullPath}: {ex.Message}");
        }

        var totalLines = lines.Length;

        if (endLine > totalLines)
            return Task.FromResult($"[ERROR] End line {endLine} exceeds file length ({totalLines} lines)");

        var before = lines.Take(startLine - 1).ToList();
        var after = lines.Skip(endLine).ToList();

        // Normalize line endings in the replacement so CRLF input doesn't
        // leave stray '\r' characters at the end of lines.
        var newLines = LineEndings.Normalize(newContent).Split('\n');

        // Keep the file's existing line-ending style instead of forcing
        // Environment.NewLine, which would rewrite the whole file's endings.
        var newLine = LineEndings.Detect(original);

        // Preserve the original file's trailing-newline presence: patching must
        // not add or remove a newline outside the replaced range (the same
        // "only touch what you patched" principle EditFile follows).
        var hadTrailingNewline = original.Length > 0 &&
            (original[^1] == '\n' || original[^1] == '\r');

        var allLines = before.Concat(newLines).Concat(after).ToList();
        var output = string.Join(newLine, allLines);
        if (hadTrailingNewline)
            output += newLine;

        try
        {
            File.WriteAllText(fullPath, output);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // File-system failures must come back as tool errors: an unhandled
            // exception would crash the whole agent run instead of letting the
            // model see the problem and retry.
            return Task.FromResult($"[ERROR] Failed to write {fullPath}: {ex.Message}");
        }

        return Task.FromResult(
            $"[OK] Replaced lines {startLine}-{endLine} ({endLine - startLine + 1} lines) " +
            $"with {newLines.Length} lines in {fullPath}. New total: {allLines.Count} lines");
    }

    /// <inheritdoc/>
    public string FormatResult(object? result)
    {
        // Show errors, suppress successful patches (the model already knows what
        // changed; consistent with ReadFile/WriteFile/EditFile).
        var str = result?.ToString() ?? "";
        return str.StartsWith("[ERROR]") ? str : "";
    }
}
