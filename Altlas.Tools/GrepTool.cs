using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using Altlas.Core;

namespace Altlas.Tools;

/// <summary>
/// Searches file contents using regex pattern matching (ripgrep-style).
/// </summary>
public sealed class GrepTool : IToolFormatter
{
    private readonly string _workingDirectory;

    public GrepTool(string workingDirectory)
    {
        _workingDirectory = workingDirectory;
    }

    [Description("Search file contents by regex, recursively through subdirectories. Output: file:line: content.")]
    public Task<string> Search(
        [Description("Regex to match on each line.")] string pattern,
        [Description("Directory to search. Default: '.'.")] string path = ".",
        [Description("Glob filter on file names or paths, e.g. '*.cs' matches at any depth. Default: '*'.")] string include = "*",
        [Description("Max matched lines. Default: 50.")] int maxResults = 50,
        [Description("Prefix hits with 'file:line:'. Default: true.")] bool showLineNumbers = true,
        [Description("Case-insensitive match. Default: false.")] bool ignoreCase = false,
        [Description("Context lines before/after each hit. Default: 0.")] int context = 0,
        [Description("Return only file names. Default: false.")] bool filesOnly = false)
    {
        var searchPath = Path.IsPathRooted(path)
            ? path
            : Path.Combine(_workingDirectory, path);

        if (!Directory.Exists(searchPath))
            return Task.FromResult($"[ERROR] Directory not found: {searchPath}");

        // Parse the pattern up front so invalid regexes return a tool
        // error instead of throwing out of the tool.
        Regex regex;
        try
        {
            regex = new Regex(pattern, RegexOptions.Compiled |
                (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None));
        }
        catch (ArgumentException ex)
        {
            return Task.FromResult($"[ERROR] Invalid regex '{pattern}': {ex.Message}");
        }

        // Filter files with the same matcher used by GlobTool: a bare pattern such as
        // "*.cs" is matched against the file name (so nested files are included), while
        // a pattern with a directory separator is matched against the relative path.
        // Passing patterns like "**/*.cs" straight to Directory.EnumerateFiles
        // throws IOException ("**" is parsed as a subdirectory name).
        var includeMatch = string.IsNullOrEmpty(include) || include == "*"
            ? null
            : GlobTool.CreatePathMatcher(include);

        var results = new List<string>();
        var matchedFiles = new HashSet<string>();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MatchType = MatchType.Simple,
        };

        foreach (var file in Directory.EnumerateFiles(searchPath, "*", options))
        {
            if (results.Count >= maxResults || (filesOnly && matchedFiles.Count >= maxResults)) break;

            var relativePath = Path.GetRelativePath(_workingDirectory, file).Replace('\\', '/');
            if (includeMatch != null && !includeMatch(relativePath))
                continue;

            if (filesOnly && matchedFiles.Contains(relativePath))
                continue;

            try
            {
                // ripgrep-style: skip binary files (detect a NUL byte in the
                // first chunk) instead of spewing decoded garbage.
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var probe = new byte[Math.Min(8192, fs.Length)];
                var read = fs.Read(probe, 0, probe.Length);
                if (probe.AsSpan(0, read).IndexOf((byte)0) >= 0)
                    continue;

                fs.Position = 0;
                using var reader = new StreamReader(fs);
                var lines = reader.ReadToEnd().Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    var line = lines[i].TrimEnd('\r');
                    if (string.IsNullOrEmpty(line) && i == lines.Length - 1) continue;

                    if (results.Count >= maxResults) break;

                    if (!regex.IsMatch(line)) continue;

                    if (filesOnly)
                    {
                        matchedFiles.Add(relativePath);
                        continue;
                    }

                    // Match line: "file:line: content"
                    results.Add(
                        showLineNumbers
                            ? $"{relativePath}:{i + 1}: {line}"
                            : $"{relativePath}: {line}");

                    // Context lines: grep convention is "-" before and "+" after.
                    for (var c = 1; c <= context && i - c >= 0; c++)
                        results.Add($"{relativePath}:{i + 1 - c}- {lines[i - c].TrimEnd('\r')}");
                    for (var c = 1; c <= context && i + c < lines.Length; c++)
                        results.Add($"{relativePath}:{i + 1 + c}+ {lines[i + c].TrimEnd('\r')}");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Skip unreadable/binary-ish files, like ripgrep does.
            }
        }

        if (results.Count == 0 && matchedFiles.Count == 0)
            return Task.FromResult($"[No matches found for '{pattern}' in {searchPath}]");

        if (filesOnly)
            return Task.FromResult(string.Join("\n", matchedFiles));

        return Task.FromResult(string.Join("\n", results));
    }

    /// <inheritdoc/>
    public string FormatResult(object? result)
    {
        // Single console line: first few matches inline, then an overflow count.
        var str = result?.ToString() ?? "";
        if (str.StartsWith("[ERROR]") || str.StartsWith("[No matches"))
            return str;

        var lines = str.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0)
            return "(no matches)";

        const int preview = 5;
        var text = string.Join(" | ", lines.Take(preview));

        if (lines.Length > preview)
            text += $" (+{lines.Length - preview} more matches)";

        return text.Length > 300 ? text[..299] + "…" : text;
    }
}
