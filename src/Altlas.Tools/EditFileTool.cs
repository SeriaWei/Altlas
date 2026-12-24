using System.ComponentModel;
using Altlas.Core;
using Altlas.Core.Logging;

namespace Altlas.Tools;

/// <summary>
/// Edits a file by replacing an exact string match.
/// Matching is line-ending tolerant: CRLF, CR, and LF are treated as
/// equivalent, so an LF oldString still matches a CRLF file (and vice versa).
/// Only the matched ranges are rewritten; the rest of the file keeps its
/// original bytes, including its line endings.
/// </summary>
/// <remarks>
/// The preferred tool for targeted changes: matching is by content, not by
/// line number, so it stays correct even after earlier edits shifted lines.
/// <see cref="FilePatchTool"/> exists for rewriting whole known ranges of lines.
/// </remarks>
public sealed class EditFileTool : ToolBase
{
    private readonly WorkspaceContext _workspace;

    public EditFileTool(WorkspaceContext workspace) : base("EditFile", nameof(Edit))
    {
        _workspace = workspace;
    }

    public EditFileTool(string workingDirectory) : this(new WorkspaceContext(workingDirectory)) { }

    public override ToolCapabilities Capabilities { get; } = new() { MutatesFiles = true };

    [Description("Replace an exact string in a file - the preferred way to make a targeted edit. Matching is by content, not line numbers, so earlier edits never invalidate it. Line endings are matched leniently: CRLF and LF are equivalent. Use FilePatch instead to rewrite a whole known range of lines.")]
    public Task<string> Edit(
        [Description("File path, relative to the working directory or absolute.")] string path,
        [Description("Exact text to replace, including whitespace. Add context to make it unique. Line endings may differ from the file.")] string oldString,
        [Description("Replacement text.")] string newString,
        [Description("Replace all matches. Default: false.")] bool replaceAll = false)
    {
        var fullPath = _workspace.Resolve(path);

        if (!File.Exists(fullPath))
        {
            Log.Warning("file", $"EditFile: file not found: {fullPath}");
            return Task.FromResult($"[ERROR] File not found: {fullPath}");
        }

        if (oldString.Length == 0)
            return Task.FromResult("[ERROR] oldString must not be empty.");

        if (string.Equals(oldString, newString, StringComparison.Ordinal))
            return Task.FromResult("[ERROR] oldString and newString are identical; no change was made.");

        if (_workspace.FileReads?.CheckCanModify(fullPath) is { } blocked)
            return Task.FromResult(blocked);

        string content;
        try
        {
            content = File.ReadAllText(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Error("file", $"EditFile: failed to read {fullPath}", ex);
            return Task.FromResult($"[ERROR] Failed to read {fullPath}: {ex.Message}");
        }

        string result;
        int replacements;

        // Fast path: exact match. Only the matched range is rewritten, so every
        // other byte (including the file's line endings) is left untouched.
        var exactMatches = FindAll(content, oldString);
        if (exactMatches.Count > 0)
        {
            if (!replaceAll && exactMatches.Count > 1)
            {
                Log.Warning("file", $"EditFile: {exactMatches.Count} matches in {fullPath}; refused without replaceAll");
                return Task.FromResult(MultipleMatchesError(
                    fullPath, exactMatches.Count, exactMatches.Select(i => LineNumberAt(content, i)).ToList()));
            }

            result = replaceAll
                ? content.Replace(oldString, newString, StringComparison.Ordinal)
                : ReplaceFirst(content, oldString, newString);
            replacements = exactMatches.Count;
        }
        else
        {
            // Fallback: match with line endings normalized to LF. Match positions are
            // mapped back onto the original content so only the matched ranges are
            // rewritten; the rest of the file keeps its original line endings.
            var normalizedOld = LineEndings.Normalize(oldString);
            var normalizedContent = LineEndings.Normalize(content);
            var normalizedMatches = FindAll(normalizedContent, normalizedOld);

            if (normalizedMatches.Count == 0)
            {
                // The most common edit failure: the needle simply is not in the file.
                Log.Warning("file",
                    $"EditFile: oldString ({oldString.Length} chars) not found in {fullPath} " +
                    $"({content.Length} chars)");
                return Task.FromResult(StringNotFoundError(fullPath, normalizedContent, normalizedOld));
            }

            if (!replaceAll && normalizedMatches.Count > 1)
            {
                Log.Warning("file",
                    $"EditFile: {normalizedMatches.Count} matches in {fullPath}; refused without replaceAll");
                return Task.FromResult(MultipleMatchesError(
                    fullPath, normalizedMatches.Count, normalizedMatches.Select(i => LineNumberAt(normalizedContent, i)).ToList()));
            }

            // Inserted text uses the file's dominant line ending to avoid mixing styles.
            var newLine = LineEndings.Detect(content);
            var normalizedNew = LineEndings.Convert(newString, newLine);

            result = ReplaceNormalizedRanges(content, normalizedMatches, normalizedOld.Length, normalizedNew);
            replacements = normalizedMatches.Count;
        }

        try
        {
            // Keep the file's original encoding: re-encoding would silently corrupt
            // a UTF-16 file or strip a UTF-8 BOM the reader honours.
            FileEncoding.WriteAllText(fullPath, result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Error("file", $"EditFile: failed to write {fullPath}", ex);
            return Task.FromResult($"[ERROR] Failed to write {fullPath}: {ex.Message}");
        }

        _workspace.FileReads?.Record(fullPath);
        Log.Info("file",
            $"Edited {fullPath}: {replacements} replacement(s), {content.Length} -> {result.Length} chars");

        return Task.FromResult($"[OK] Replaced {replacements} occurrence(s) in {fullPath}");
    }

    /// <inheritdoc/>
    public override ToolProgressSpec? Progress { get; } = new("path", "newString");

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args) =>
        args.Path("path", _workspace.CurrentDirectory) is { } path
            ? ToolDisplay.Join(path, args.Flag("replaceAll") ? "(all)" : null)
            : ToolDisplay.Generic(args);

    /// <inheritdoc/>
    public override string FormatResult(object? result)
    {
        // Show errors, suppress successful edits (the model already knows what
        // changed; consistent with ReadFile/WriteFile).
        var str = result?.ToString() ?? "";
        return str.StartsWith("[ERROR]") ? str : "";
    }

    private static string ReplaceFirst(string content, string oldValue, string newValue)
    {
        var idx = content.IndexOf(oldValue, StringComparison.Ordinal);
        if (idx < 0) return content;
        return string.Concat(content.AsSpan(0, idx), newValue, content.AsSpan(idx + oldValue.Length));
    }

    /// <summary>
    /// Finds all non-overlapping occurrences of <paramref name="value"/> in
    /// <paramref name="content"/>, left to right.
    /// </summary>
    private static List<int> FindAll(string content, string value)
    {
        var positions = new List<int>();
        int index = 0;
        while ((index = content.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            positions.Add(index);
            index += value.Length;
        }
        return positions;
    }

    /// <summary>
    /// Replaces the ranges identified by positions in the LF-normalized view of
    /// <paramref name="content"/>. Ranges are replaced right-to-left on the
    /// original string so earlier positions stay valid.
    /// </summary>
    private static string ReplaceNormalizedRanges(
        string content, List<int> normalizedPositions, int normalizedOldLength, string replacement)
    {
        // Map each normalized character to its span in the original string.
        // A normalized '\n' may come from '\n', '\r', or '\r\n' in the original.
        var starts = new List<int>(content.Length);
        var ends = new List<int>(content.Length);
        for (int i = 0; i < content.Length;)
        {
            starts.Add(i);
            int consumed = content[i] == '\r' && i + 1 < content.Length && content[i + 1] == '\n' ? 2 : 1;
            ends.Add(i + consumed);
            i += consumed;
        }

        var result = content;
        for (int m = normalizedPositions.Count - 1; m >= 0; m--)
        {
            int originalStart = starts[normalizedPositions[m]];
            int originalEnd = ends[normalizedPositions[m] + normalizedOldLength - 1];
            result = string.Concat(result.AsSpan(0, originalStart), replacement, result.AsSpan(originalEnd));
        }
        return result;
    }

    private static string MultipleMatchesError(string fullPath, int count, IReadOnlyList<int> lines)
    {
        var shown = string.Join(", ", lines.Take(5));
        if (lines.Count > 5)
            shown += ", ...";

        return $"[ERROR] Found {count} occurrences of the string in {fullPath} (lines {shown}). " +
               $"Provide a more unique oldString (include surrounding context), " +
               $"or use replaceAll=true to replace all.";
    }

    /// <summary>
    /// Not-found error without echoing oldString: the model already knows what
    /// it searched for, and echoing a large needle would bloat the error. Adds a
    /// candidate line when only whitespace or case differs, which is the usual cause.
    /// </summary>
    private static string StringNotFoundError(string fullPath, string normalizedContent, string normalizedOld)
    {
        var message = $"[ERROR] String not found in {fullPath}. The oldString does not match the file content " +
                      "exactly (whitespace and indentation matter; line endings are matched leniently). " +
                      "Use ReadFile to inspect the current content, then retry with an oldString that matches it.";

        var firstLine = normalizedOld.Split('\n').FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
        var target = firstLine?.Trim();
        if (string.IsNullOrEmpty(target) || target.Length < 3)
            return message;

        var contentLines = normalizedContent.Split('\n');
        for (var i = 0; i < contentLines.Length; i++)
        {
            var trimmed = contentLines[i].Trim();
            if (string.Equals(trimmed, target, StringComparison.Ordinal) ||
                string.Equals(trimmed, target, StringComparison.OrdinalIgnoreCase))
            {
                var preview = trimmed.Length > 120 ? trimmed[..120] + "…" : trimmed;
                return message + $" Closest match at line {i + 1}: {preview}";
            }
        }

        return message;
    }

    /// <summary>1-based line number of a character offset, handling CRLF, CR and LF.</summary>
    private static int LineNumberAt(string content, int index)
    {
        var line = 1;
        var limit = Math.Min(index, content.Length);
        for (var i = 0; i < limit; i++)
        {
            if (content[i] == '\r')
            {
                line++;
                if (i + 1 < limit && content[i + 1] == '\n')
                    i++;
            }
            else if (content[i] == '\n')
            {
                line++;
            }
        }

        return line;
    }
}