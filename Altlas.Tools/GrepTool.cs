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
public sealed class GrepTool : ToolBase
{
    /// <summary>Maximum characters of a hit or context line echoed to the model.</summary>
    internal const int MaxLineChars = 2000;

    private readonly WorkspaceContext _workspace;

    public GrepTool(WorkspaceContext workspace) : base("Grep", nameof(Search))
    {
        _workspace = workspace;
    }

    public GrepTool(string workingDirectory) : this(new WorkspaceContext(workingDirectory)) { }

    [Description("Search file contents by regex, recursively through subdirectories. Respects .gitignore and skips hidden files, plus directories named bin, obj, node_modules, and .git, by default. Output: file:line: content.")]
    public Task<string> Search(
        [Description("Regex to match on each line.")] string pattern,
        [Description("Directory or single file to search. Default: '.'.")] string path = ".",
        [Description("Glob filter on file names or paths, e.g. '*.cs' matches at any depth. Default: '*'.")] string include = "*",
        [Description("Max matched lines. Default: 50.")] int maxResults = 50,
        [Description("Prefix hits with 'file:line:'. Default: true.")] bool showLineNumbers = true,
        [Description("Case-insensitive match. Default: false.")] bool ignoreCase = false,
        [Description("Context lines before/after each hit. Default: 0.")] int context = 0,
        [Description("Return only file names. Default: false.")] bool filesOnly = false,
        [Description("Optional comma-separated glob patterns to exclude, e.g. '*.g.cs,*.min.js'. A bare pattern such as 'vendor' excludes that name at any depth.")] string? exclude = null,
        [Description("Also search inside bin, obj, node_modules, and .git, which are skipped by default. Default: false.")] bool noDefaultExcludes = false,
        [Description("Include hidden files and directories (names starting with '.'). Default: false.")] bool includeHidden = false,
        [Description("Respect .gitignore files in the workspace. Default: true.")] bool respectGitIgnore = true)
    {
        var searchPath = _workspace.Resolve(path);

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
        // error instead of throwing out of the tool. Compiled is deliberately not
        // used: it builds a non-collectible dynamic assembly per call, and since .NET 7
        // interpreted regexes are at least as fast for one-shot searches like these.
        Regex regex;
        try
        {
            regex = new Regex(pattern,
                ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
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

        // Default skips plus whatever the caller excluded. An explicitly named
        // file is always searched (same rule as the include glob).
        var excludeEntries = new List<string>();
        if (!isSingleFile)
        {
            if (!noDefaultExcludes)
                excludeEntries.AddRange(GlobTool.DefaultExcludePatterns);
            if (!string.IsNullOrWhiteSpace(exclude))
                excludeEntries.AddRange(exclude.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        var isExcluded = excludeEntries.Count > 0
            ? GlobTool.CreateExcludeMatcher(excludeEntries)
            : null;

        var results = new List<string>();
        var matchedFiles = new HashSet<string>();
        var hitCount = 0; // matched lines so far; context lines are not counted
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MatchType = MatchType.Simple,
        };
        var gitIgnore = !isSingleFile && respectGitIgnore
            ? new GitIgnoreFilter(_workspace.BaseWorkspace, searchPath)
            : null;

        IEnumerable<string> files = isSingleFile
            ? [searchPath]
            : SortedFiles(searchPath, options);

        foreach (var file in files)
        {
            if (hitCount >= maxResults || (filesOnly && matchedFiles.Count >= maxResults)) break;

            var relativePath = Path.GetRelativePath(_workspace.CurrentDirectory, file).Replace('\\', '/');

            // An explicitly named file is always searched; the filters only narrow
            // directory enumeration.
            if (!isSingleFile)
            {
                var scopeRelative = Path.GetRelativePath(searchPath, file).Replace('\\', '/');
                if (!includeHidden && SearchPathRules.HasHiddenSegment(scopeRelative, allowGitDirectory: noDefaultExcludes))
                    continue;
                if (gitIgnore?.IsIgnored(file) == true)
                    continue;
                if (includeMatch != null && !includeMatch(relativePath))
                    continue;
                if (isExcluded != null && isExcluded(relativePath))
                    continue;
            }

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

                // Stream line by line instead of loading whole files into memory:
                // a huge log must not become one giant string. Leading context
                // comes from a small rolling window; trailing context is attached
                // to each hit as later lines stream past, so the per-file output
                // is identical to a whole-file implementation.
                var hits = new List<Hit>();
                var recent = new Queue<(int No, string Text)>();
                int lineNo = 0;
                bool capped = false;
                string? rawLine;

                while ((rawLine = reader.ReadLine()) != null)
                {
                    lineNo++;
                    var line = rawLine.TrimEnd('\r');

                    // Trailing context for earlier hits in this file.
                    foreach (var hit in hits)
                    {
                        if (hit.Remaining > 0 && lineNo > hit.Index && lineNo <= hit.Index + context)
                        {
                            hit.Trailing.Add((lineNo, line));
                            hit.Remaining--;
                        }
                    }

                    if (!capped && regex.IsMatch(line))
                    {
                        hitCount++;
                        hits.Add(new Hit
                        {
                            Index = lineNo,
                            Text = line,
                            Leading = context > 0 ? recent.ToList() : new List<(int No, string Text)>(),
                            Remaining = context,
                        });

                        if (filesOnly)
                        {
                            matchedFiles.Add(relativePath);
                            break; // one entry per file
                        }

                        if (hitCount >= maxResults)
                        {
                            // Stop matching, but keep streaming long enough to
                            // attach trailing context to the final hit.
                            capped = true;
                            if (context == 0) break;
                        }
                    }

                    // Rolling window of the lines before the current one.
                    if (context > 0)
                    {
                        recent.Enqueue((lineNo, line));
                        while (recent.Count > context) recent.Dequeue();
                    }

                    if (capped && lineNo >= hits[^1].Index + context) break;
                }

                if (hits.Count == 0 || filesOnly) continue;

                // Merge hits and context lines per file, deduplicating by line
                // index: a line that is trailing context for one hit and leading
                // context for the next appears once, like the grep convention.
                var byIndex = new Dictionary<int, string>();
                var hitSet = new HashSet<int>();
                foreach (var hit in hits)
                {
                    hitSet.Add(hit.Index);
                    byIndex[hit.Index] = hit.Text;
                    foreach (var (no, text) in hit.Leading) byIndex.TryAdd(no, text);
                    foreach (var (no, text) in hit.Trailing) byIndex.TryAdd(no, text);
                }

                var lastHit = hits[^1].Index;
                foreach (var (no, text) in byIndex.OrderBy(kv => kv.Key))
                {
                    // Cap echoed line length so one minified line cannot dump
                    // megabytes into the context.
                    var display = text.Length > MaxLineChars
                        ? text[..MaxLineChars] + "...[line truncated]"
                        : text;

                    if (hitSet.Contains(no))
                    {
                        results.Add(showLineNumbers
                            ? $"{relativePath}:{no}: {display}"
                            : $"{relativePath}: {display}");
                        continue;
                    }

                    // Context convention: "-" before a hit, "+" after. A line that
                    // is trailing context for one hit and leading context for the
                    // next is reported as leading ("-"), matching grep.
                    results.Add($"{relativePath}:{no}{(lastHit > no ? '-' : '+')} {display}");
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
        {
            var filesOutput = string.Join("\n", matchedFiles);
            if (matchedFiles.Count >= maxResults)
                filesOutput += $"\n[{matchedFiles.Count} files listed, capped at maxResults={maxResults} - there may be more; narrow the search or raise maxResults]";
            return Task.FromResult(filesOutput);
        }

        var output = string.Join("\n", results);

        // Hitting the cap is not distinguishable from "exactly this many" —
        // say so, or the model cannot tell whether to narrow the search.
        if (hitCount >= maxResults)
            output += $"\n[{results.Count} lines shown, capped at maxResults={maxResults} - there may be more matches; narrow the pattern or add filters, or raise maxResults]";

        return Task.FromResult(output);
    }

    /// <summary>Enumerates files in a stable path order so capped results are deterministic.</summary>
    private static List<string> SortedFiles(string directory, EnumerationOptions options)
    {
        var files = Directory.EnumerateFiles(directory, "*", options).ToList();
        files.Sort((left, right) =>
        {
            var result = string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
            return result != 0 ? result : string.CompareOrdinal(left, right);
        });
        return files;
    }

    /// <summary>One matched line with its surrounding context, collected while streaming.</summary>
    private sealed class Hit
    {
        public required int Index { get; init; }
        public required string Text { get; init; }
        public List<(int No, string Text)> Leading { get; init; } = new();
        public List<(int No, string Text)> Trailing { get; init; } = new();
        public int Remaining { get; set; }
    }

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args)
    {
        if (args.Raw("pattern") is not { } pattern)
            return ToolDisplay.Generic(args);

        return Scope(args) is { } scope ? $"{pattern} ({scope})" : pattern;
    }

    /// <summary>Non-default search scope, e.g. <c>src/, *.cs</c>.</summary>
    private string? Scope(ToolCallArguments args)
    {
        var parts = new List<string>(2);

        if (args.Path("path", _workspace.CurrentDirectory) is { } path && path != ".")
            parts.Add(path.EndsWith('/') ? path : path + "/");

        if (args.Raw("include") is { } include && include != "*")
            parts.Add(include);

        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    /// <inheritdoc/>
    public override string FormatResult(object? result)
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
