using System.ComponentModel;
using Altlas.Core;
using Altlas.Core.Logging;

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
public sealed class FilePatchTool : ToolBase
{
    private readonly WorkspaceContext _workspace;

    public FilePatchTool(WorkspaceContext workspace) : base("FilePatch", nameof(Patch))
    {
        _workspace = workspace;
    }

    public FilePatchTool(string workingDirectory) : this(new WorkspaceContext(workingDirectory)) { }

    public override ToolCapabilities Capabilities { get; } = new() { MutatesFiles = true };

    [Description("Replace a 1-based, inclusive range of lines with new content - for rewriting a whole known block of lines (e.g., a full function). Prefer EditFile for smaller edits; line numbers must reflect the current file and drift after any insertion or deletion.")]
    public Task<string> Patch(
        [Description("File path, relative to the working directory or absolute.")] string path,
        [Description("First line to replace (1-based).")] int startLine,
        [Description("Last line to replace (1-based, inclusive). Must be >= startLine.")] int endLine,
        [Description("Replacement lines separated by '\\n' (CRLF is also accepted). Other lines are kept.")] string newContent)
    {
        var fullPath = _workspace.Resolve(path);

        if (!File.Exists(fullPath))
        {
            Log.Warning("file", $"FilePatch: file not found: {fullPath}");
            return Task.FromResult($"[ERROR] File not found: {fullPath}");
        }

        if (_workspace.FileReads?.CheckCanModify(fullPath) is { } blocked)
            return Task.FromResult(blocked);

        if (startLine < 1 || endLine < startLine)
        {
            Log.Warning("file", $"FilePatch: invalid line range start={startLine}, end={endLine} in {fullPath}");
            return Task.FromResult($"[ERROR] Invalid line range: start={startLine}, end={endLine}");
        }

        string original;
        string[] lines;
        try
        {
            // Read once: the line array is derived from the same text so a patch can
            // never compute its ranges against content the file no longer has.
            original = File.ReadAllText(fullPath);
            lines = SplitLines(original);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Error("file", $"FilePatch: failed to read {fullPath}", ex);
            return Task.FromResult($"[ERROR] Failed to read {fullPath}: {ex.Message}");
        }

        var totalLines = lines.Length;

        if (endLine > totalLines)
        {
            Log.Warning("file",
                $"FilePatch: end line {endLine} exceeds {fullPath} ({totalLines} lines)");
            return Task.FromResult($"[ERROR] End line {endLine} exceeds file length ({totalLines} lines)");
        }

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
            // Keep the file's original encoding; patching must not silently re-encode it.
            FileEncoding.WriteAllText(fullPath, output);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // File-system failures must come back as tool errors: an unhandled
            // exception would crash the whole agent run instead of letting the
            // model see the problem and retry.
            Log.Error("file", $"FilePatch: failed to write {fullPath}", ex);
            return Task.FromResult($"[ERROR] Failed to write {fullPath}: {ex.Message}");
        }

        _workspace.FileReads?.Record(fullPath);
        Log.Info("file",
            $"Patched {fullPath}: lines {startLine}-{endLine} ({endLine - startLine + 1} lines) " +
            $"replaced by {newLines.Length}; {totalLines} -> {allLines.Count} lines");

        return Task.FromResult(
            $"[OK] Replaced lines {startLine}-{endLine} ({endLine - startLine + 1} lines) " +
            $"with {newLines.Length} lines in {fullPath}. New total: {allLines.Count} lines");
    }

    /// <summary>
    /// Splits text into lines the same way <see cref="File.ReadAllLines"/> does, without a
    /// second file read: CRLF, CR and LF are all line breaks, and a trailing break does
    /// not produce a final empty line.
    /// </summary>
    private static string[] SplitLines(string text)
    {
        if (text.Length == 0)
            return Array.Empty<string>();

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var parts = normalized.Split('\n');

        return normalized.EndsWith('\n') ? parts[..^1] : parts;
    }

    /// <inheritdoc/>
    public override ToolProgressSpec? Progress { get; } = new("path", "newContent");

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args)
    {
        if (args.Path("path", _workspace.CurrentDirectory) is not { } path)
            return ToolDisplay.Generic(args);

        var start = args.Int("startLine");
        var end = args.Int("endLine");
        return start is null || end is null ? path : $"{path}:{start}-{end}";
    }

    /// <inheritdoc/>
    public override string FormatResult(object? result)
    {
        // Show errors, suppress successful patches (the model already knows what
        // changed; consistent with ReadFile/WriteFile/EditFile).
        var str = result?.ToString() ?? "";
        return str.StartsWith("[ERROR]") ? str : "";
    }
}
