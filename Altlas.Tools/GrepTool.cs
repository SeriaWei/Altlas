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

    /// <summary>
    /// Searches file contents using a regex pattern.
    /// </summary>
    /// <param name="pattern">Regex pattern to search for.</param>
    /// <param name="path">Directory to search in. Default: "." (working directory).</param>
    /// <param name="include">File name/path glob filter, e.g. "*.cs", "**/*.cs", "{src,tests}/**/*.cs". Default: "*" (all files).</param>
    /// <param name="maxResults">Maximum number of matched lines. Default: 50.</param>
    /// <param name="showLineNumbers">If true, prefix each result with "file:line: " format. Default: true.</param>
    /// <param name="ignoreCase">Case-insensitive matching (grep -i). Default: false.</param>
    /// <param name="context">Show this many lines of context around each match (grep -C). Default: 0.</param>
    /// <param name="filesOnly">List only file names containing matches (grep -l). Default: false.</param>
    public Task<string> Search(
        string pattern,
        string path = ".",
        string include = "*",
        int maxResults = 50,
        bool showLineNumbers = true,
        bool ignoreCase = false,
        int context = 0,
        bool filesOnly = false)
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

        // Filter files with the same glob→regex converter used by GlobTool.
        // Passing patterns like "**/*.cs" straight to Directory.EnumerateFiles
        // throws IOException ("**" is parsed as a subdirectory name).
        var includeRegex = string.IsNullOrEmpty(include) || include == "*"
            ? null
            : new Regex(GlobTool.GlobToRegex(include), RegexOptions.Compiled);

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
            if (includeRegex != null && !includeRegex.IsMatch(relativePath))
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
