using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using Altlas.Core;

namespace Altlas.Tools;

/// <summary>
/// Searches file contents using regex pattern matching (ripgrep-style).
/// </summary>
/// <remarks>
/// Like <c>rg</c>, the <c>path</c> argument accepts either a directory (searched
/// recursively) or a single file (searched in isolation).
/// </remarks>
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
        [Description("Directory or single file to search. Default: '.'.")] string path = ".",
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

        // Accept a single file as well as a directory: `grep pattern file` is the
        // most natural way to search one file, and reporting "Directory not found"
        // for a path that exists as a file is actively misleading.
        var isSingleFile = File.Exists(searchPath);
        if (!isSingleFile && !Directory.Exists(searchPath))
            return Task.FromResult($"[ERROR] Path not found: {searchPath}");

        // Guard the arguments that would otherwise produce a misleading result:
        // maxResults <= 0 used to trip the budget check on the very first line and
        // report "No matches", and a negative context silently disabled context.
        maxResults = Math.Max(1, maxResults);
        context = Math.Max(0, context);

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
        var hitCount = 0; // matched lines so far; context lines are not counted
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MatchType = MatchType.Simple,
        };

        IEnumerable<string> files = isSingleFile
            ? [searchPath]
            : Directory.EnumerateFiles(searchPath, "*", options);

        foreach (var file in files)
        {
            if (hitCount >= maxResults || (filesOnly && matchedFiles.Count >= maxResults)) break;

            var relativePath = Path.GetRelativePath(_workingDirectory, file).Replace('\\', '/');

            // An explicitly named file is always searched; the include glob only
            // narrows directory enumeration.
            if (!isSingleFile && includeMatch != null && !includeMatch(relativePath))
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

                // Collect hit indices first: context is merged in a second pass so
                // that leading context prints before its hit (grep's order) and two
                // nearby hits do not print the same context line twice. Context
                // lines deliberately do not count against maxResults, which is
                // documented as a limit on matched lines.
                var hits = new List<int>();
                for (var i = 0; i < lines.Length; i++)
                {
                    var text = lines[i].TrimEnd('\r');
                    if (string.IsNullOrEmpty(text) && i == lines.Length - 1) continue;
                    if (!regex.IsMatch(text)) continue;

                    hits.Add(i);
                    if (filesOnly) break;                        // one entry per file
                    if (++hitCount >= maxResults) break;
                }

                if (hits.Count == 0) continue;

                if (filesOnly)
                {
                    matchedFiles.Add(relativePath);
                    continue;
                }

                var hitSet = new HashSet<int>(hits);
                var emitted = new SortedSet<int>();
                foreach (var hit in hits)
                {
                    var to = Math.Min(lines.Length - 1, hit + context);
                    for (var i = Math.Max(0, hit - context); i <= to; i++)
                        emitted.Add(i);
                }

                foreach (var i in emitted)
                {
                    var text = lines[i].TrimEnd('\r');
                    if (hitSet.Contains(i))
                    {
                        results.Add(showLineNumbers
                            ? $"{relativePath}:{i + 1}: {text}"
                            : $"{relativePath}: {text}");
                        continue;
                    }

                    // Context convention: "-" before a hit, "+" after. A line that
                    // is trailing context for one hit and leading context for the
                    // next is reported as leading ("-"), matching grep.
                    // hits is sorted, so "is there a hit below this line?" is O(1).
                    var leadsIntoHit = hits[^1] > i;
                    results.Add($"{relativePath}:{i + 1}{(leadsIntoHit ? '-' : '+')} {text}");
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
