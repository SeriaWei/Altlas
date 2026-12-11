using System.ComponentModel;
using Altlas.Core;

namespace Altlas.Tools;

/// <summary>
/// Edits a file by replacing an exact string match.
/// Matching is line-ending tolerant: CRLF, CR, and LF are treated as
/// equivalent, so an LF oldString still matches a CRLF file (and vice versa).
/// Only the matched ranges are rewritten; the rest of the file keeps its
/// original bytes, including its line endings.
/// </summary>
public sealed class EditFileTool : IToolFormatter
{
    private readonly string _workingDirectory;

    public EditFileTool(string workingDirectory)
    {
        _workingDirectory = workingDirectory;
    }

    [Description("Replace an exact string in a file. Line endings are matched leniently: CRLF and LF are equivalent.")]
    public Task<string> Edit(
        [Description("File path, relative to the working directory or absolute.")] string path,
        [Description("Exact text to replace, including whitespace. Add context to make it unique. Line endings may differ from the file.")] string oldString,
        [Description("Replacement text.")] string newString,
        [Description("Replace all matches. Default: false.")] bool replaceAll = false)
    {
        var fullPath = Path.IsPathRooted(path)
            ? path
            : Path.Combine(_workingDirectory, path);

        if (!File.Exists(fullPath))
            return Task.FromResult($"[ERROR] File not found: {fullPath}");

        if (oldString.Length == 0)
            return Task.FromResult("[ERROR] oldString must not be empty.");

        var content = File.ReadAllText(fullPath);

        // Fast path: exact match. Only the matched range is rewritten, so every
        // other byte (including the file's line endings) is left untouched.
        var exactMatches = FindAll(content, oldString);
        if (exactMatches.Count > 0)
        {
            if (!replaceAll && exactMatches.Count > 1)
                return Task.FromResult(MultipleMatchesError(fullPath, exactMatches.Count));

            var exactResult = replaceAll
                ? content.Replace(oldString, newString, StringComparison.Ordinal)
                : ReplaceFirst(content, oldString, newString);

            File.WriteAllText(fullPath, exactResult);
            return Task.FromResult($"[OK] Replaced {exactMatches.Count} occurrence(s) in {fullPath}");
        }

        // Fallback: match with line endings normalized to LF. Match positions are
        // mapped back onto the original content so only the matched ranges are
        // rewritten; the rest of the file keeps its original line endings.
        var normalizedOld = LineEndings.Normalize(oldString);
        var normalizedMatches = FindAll(LineEndings.Normalize(content), normalizedOld);

        if (normalizedMatches.Count == 0)
            return Task.FromResult($"[ERROR] String not found in {fullPath}:\n{oldString}");

        if (!replaceAll && normalizedMatches.Count > 1)
            return Task.FromResult(MultipleMatchesError(fullPath, normalizedMatches.Count));

        // Inserted text uses the file's dominant line ending to avoid mixing styles.
        var newLine = LineEndings.Detect(content);
        var normalizedNew = LineEndings.Convert(newString, newLine);

        var result = ReplaceNormalizedRanges(content, normalizedMatches, normalizedOld.Length, normalizedNew);
        File.WriteAllText(fullPath, result);

        return Task.FromResult($"[OK] Replaced {normalizedMatches.Count} occurrence(s) in {fullPath}");
    }

    /// <inheritdoc/>
    public string FormatResult(object? result)
    {
        // Always show: success or error, the user needs to know what changed
        return result?.ToString() ?? "";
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

    private static string MultipleMatchesError(string fullPath, int count) =>
        $"[ERROR] Found {count} occurrences of the string in {fullPath}. " +
        $"Provide a more unique oldString (include surrounding context), " +
        $"or use replaceAll=true to replace all.";
}