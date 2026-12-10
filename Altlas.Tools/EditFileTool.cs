using System.ComponentModel;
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

    [Description("Replace an exact string in a file.")]
    public Task<string> Edit(
        [Description("File path, relative to the working directory or absolute.")] string path,
        [Description("Exact text to replace, including whitespace. Add context to make it unique.")] string oldString,
        [Description("Replacement text.")] string newString,
        [Description("Replace all matches. Default: false.")] bool replaceAll = false)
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
