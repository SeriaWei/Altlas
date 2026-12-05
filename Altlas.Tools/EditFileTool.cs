using Altlas.Core;

namespace Altlas.Tools;

/// <summary>
/// Edits a file by replacing an exact string match.
/// </summary>
public sealed class EditFileTool : IToolFormatter
{
    private readonly string _workingDirectory;

    public EditFileTool(string workingDirectory)
    {
        _workingDirectory = workingDirectory;
    }

    /// <summary>
    /// Replaces the first (or all) occurrence(s) of oldString with newString in a file.
    /// When replaceAll=false and multiple matches exist, returns an error so the caller
    /// can provide a more unique oldString or use replaceAll=true.
    /// </summary>
    /// <param name="path">File path (relative to working directory or absolute).</param>
    /// <param name="oldString">The exact string to find.</param>
    /// <param name="newString">The replacement string.</param>
    /// <param name="replaceAll">If true, replaces all occurrences. If false, replaces only the first. Default: false.</param>
    public Task<string> Edit(
        string path,
        string oldString,
        string newString,
        bool replaceAll = false)
    {
        var fullPath = Path.IsPathRooted(path)
            ? path
            : Path.Combine(_workingDirectory, path);

        if (!File.Exists(fullPath))
            return Task.FromResult($"[ERROR] File not found: {fullPath}");

        var content = File.ReadAllText(fullPath);

        if (!content.Contains(oldString))
            return Task.FromResult($"[ERROR] String not found in {fullPath}:\n{oldString}");

        var matchCount = System.Text.RegularExpressions.Regex.Matches(
            content, System.Text.RegularExpressions.Regex.Escape(oldString)).Count;

        if (!replaceAll && matchCount > 1)
        {
            return Task.FromResult(
                $"[ERROR] Found {matchCount} occurrences of the string in {fullPath}. " +
                $"Provide a more unique oldString (include surrounding context), " +
                $"or use replaceAll=true to replace all.");
        }

        var result = replaceAll
            ? System.Text.RegularExpressions.Regex.Replace(
                content, System.Text.RegularExpressions.Regex.Escape(oldString), newString)
            : ReplaceFirst(content, oldString, newString);

        File.WriteAllText(fullPath, result);

        return Task.FromResult($"[OK] Replaced {matchCount} occurrence(s) in {fullPath}");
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
        return content.Substring(0, idx) + newValue + content.Substring(idx + oldValue.Length);
    }
}
