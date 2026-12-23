using System.ComponentModel;
using System.Text;
using Altlas.Core;

namespace Altlas.Tools;

/// <summary>
/// Searches for files matching a glob pattern.
/// </summary>
public sealed class GlobTool : ToolBase
{
    /// <summary>
    /// Directory names skipped unless the caller opts in: build output and VCS
    /// internals dominate any recursive search with generated files. Shared with
    /// <see cref="GrepTool"/> so both tools skip the same noise.
    /// </summary>
    internal static readonly IReadOnlyList<string> DefaultExcludePatterns = new[] { "bin", "obj", "node_modules", ".git" };

    private readonly WorkspaceContext _workspace;

    public GlobTool(WorkspaceContext workspace) : base("Glob", nameof(Search))
    {
        _workspace = workspace;
    }

    public GlobTool(string workingDirectory) : this(new WorkspaceContext(workingDirectory)) { }

    [Description("Find files by glob pattern, recursively through subdirectories (supports **, *, ?, {a,b}). Respects .gitignore and skips hidden files, plus directories named bin, obj, node_modules, and .git, by default.")]
    public Task<string> Search(
        [Description("Glob pattern. A bare pattern like '*.cs' matches at any depth; include a directory like 'src/*.cs' to narrow it.")] string pattern,
        [Description("Directory to search. Default: '.'.")] string path = ".",
        [Description("Max paths to return. Default: 50.")] int maxResults = 50,
        [Description("Optional comma-separated glob patterns to exclude, e.g. '**/obj/**,**/bin/**,*.g.cs'. A bare pattern such as 'bin' excludes that name at any depth, and a directory pattern excludes everything beneath it.")] string? exclude = null,
        [Description("Match case-insensitively. Default: true.")] bool ignoreCase = true,
        [Description("Also search inside bin, obj, node_modules, and .git, which are skipped by default. Default: false.")] bool noDefaultExcludes = false,
        [Description("Include hidden files and directories (names starting with '.'). Default: false.")] bool includeHidden = false,
        [Description("Respect .gitignore files in the workspace. Default: true.")] bool respectGitIgnore = true)
    {
        var searchPath = _workspace.Resolve(path);

        if (!Directory.Exists(searchPath))
            return Task.FromResult($"[ERROR] Directory not found: {searchPath}");

        // maxResults <= 0 would otherwise return an empty result that reads as
        // "no files match" rather than as bad input (same guard Grep uses).
        maxResults = Math.Max(1, maxResults);

        try
        {
            // Match with our own glob→regex converter instead of passing the
            // pattern to Directory.EnumerateFiles: patterns like "**/*.{a,b}"
            // contain characters that are invalid in Windows search paths
            // ("**" is parsed as a subdirectory name, "{" is literal), which
            // throws IOException before any file is ever looked at.
            var isMatch = CreatePathMatcher(pattern, ignoreCase);

            // Default skips plus whatever the caller excluded.
            var excludeEntries = new List<string>();
            if (!noDefaultExcludes)
                excludeEntries.AddRange(DefaultExcludePatterns);
            if (!string.IsNullOrWhiteSpace(exclude))
                excludeEntries.AddRange(exclude.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

            var isExcluded = excludeEntries.Count > 0
                ? CreateExcludeMatcher(excludeEntries, ignoreCase)
                : null;

            var results = new List<string>();
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MatchType = MatchType.Simple,
            };
            var gitIgnore = respectGitIgnore
                ? new GitIgnoreFilter(_workspace.BaseWorkspace, searchPath)
                : null;

            var files = Directory.EnumerateFiles(searchPath, "*", options).ToList();
            files.Sort((left, right) =>
            {
                var result = string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
                return result != 0 ? result : string.CompareOrdinal(left, right);
            });

            foreach (var file in files)
            {
                if (results.Count >= maxResults) break;

                var relativePath = Path.GetRelativePath(_workspace.CurrentDirectory, file)
                    .Replace('\\', '/');
                var scopeRelative = Path.GetRelativePath(searchPath, file).Replace('\\', '/');
                if (!includeHidden && SearchPathRules.HasHiddenSegment(scopeRelative, allowGitDirectory: noDefaultExcludes))
                    continue;
                if (gitIgnore?.IsIgnored(file) == true)
                    continue;
                if (!isMatch(relativePath)) continue;
                if (isExcluded is not null && isExcluded(relativePath)) continue;

                results.Add(relativePath);
            }

            if (results.Count == 0)
                return Task.FromResult($"[No files matching '{pattern}' in {searchPath}]");

            var output = string.Join("\n", results);

            // Hitting the cap is not distinguishable from "exactly this many" —
            // say so, or the model cannot tell whether to narrow the search.
            if (results.Count >= maxResults)
                output += $"\n[{results.Count} results shown, capped at maxResults={maxResults} - there may be more; narrow the pattern or raise maxResults]";

            return Task.FromResult(output);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Task.FromResult($"[ERROR] Glob failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Builds a matcher for a glob against a path relative to the working directory.
    /// A pattern without a directory separator is matched against the file name only,
    /// so <c>*.cs</c> finds nested files too (the common intent of "all C# files").
    /// A pattern containing a separator matches the full relative path, so
    /// <c>src/*.cs</c> can narrow the search to one directory.
    /// </summary>
    internal static Func<string, bool> CreatePathMatcher(string pattern, bool ignoreCase = true)
    {
        var normalized = pattern.Replace('\\', '/');
        if (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];

        var fileNameOnly = !normalized.Contains('/');
        var regex = new System.Text.RegularExpressions.Regex(
            GlobToRegex(normalized),
            System.Text.RegularExpressions.RegexOptions.Compiled | Options(ignoreCase));

        return relativePath =>
        {
            var path = relativePath.Replace('\\', '/');
            if (fileNameOnly)
            {
                var slash = path.LastIndexOf('/');
                if (slash >= 0) path = path[(slash + 1)..];
            }

            return regex.IsMatch(path);
        };
    }

    /// <summary>
    /// Builds a matcher for a list of glob exclude patterns. Each entry is matched as a
    /// glob; on top of that, an entry also excludes everything beneath a matching directory,
    /// so <c>**/obj</c> and <c>**/obj/**</c> behave the same. A bare entry such as
    /// <c>bin</c> excludes that name at any depth, matching the bare-pattern rule of the
    /// include pattern.
    /// </summary>
    internal static Func<string, bool> CreateExcludeMatcher(IEnumerable<string> entries, bool ignoreCase = true)
    {
        var normalized = entries
            .Select(e => e.StartsWith("./", StringComparison.Ordinal) ? e[2..] : e)
            .ToList();

        var regexes = normalized
            .Select(e => new System.Text.RegularExpressions.Regex(
                GlobToRegex(e),
                System.Text.RegularExpressions.RegexOptions.Compiled | Options(ignoreCase)))
            .ToList();

        var bareRegexes = normalized
            .Where(e => !e.Contains('/') && !e.Contains('\\'))
            .Select(e => new System.Text.RegularExpressions.Regex(
                GlobToRegex(e),
                System.Text.RegularExpressions.RegexOptions.Compiled | Options(ignoreCase)))
            .ToList();

        return relativePath =>
        {
            var path = relativePath.Replace('\\', '/');

            // A match against the full path, or against any parent directory of it,
            // means the entry excludes this file.
            for (var i = 0; i < regexes.Count; i++)
            {
                var candidate = path;
                while (true)
                {
                    if (regexes[i].IsMatch(candidate)) return true;
                    var slash = candidate.LastIndexOf('/');
                    if (slash < 0) break;
                    candidate = candidate[..slash];
                }
            }

            // Bare entries (e.g. "obj", "*.g.cs") match a single path segment at any depth.
            if (bareRegexes.Count > 0)
            {
                var segments = path.Split('/');
                foreach (var regex in bareRegexes)
                {
                    foreach (var segment in segments)
                    {
                        if (regex.IsMatch(segment)) return true;
                    }
                }
            }

            return false;
        };
    }

    private static System.Text.RegularExpressions.RegexOptions Options(bool ignoreCase) =>
        ignoreCase ? System.Text.RegularExpressions.RegexOptions.IgnoreCase
                   : System.Text.RegularExpressions.RegexOptions.None;

    /// <summary>
    /// Converts a glob pattern to an anchored regex.
    /// ** matches across path separators; * and ? stay within one segment.
    /// {a,b} expands to (a|b); [abc]/[a-z]/[!abc] are character classes.
    /// Backslashes in the pattern are normalized to '/'.
    /// </summary>
    internal static string GlobToRegex(string pattern, bool anchor = true)
    {
        pattern = pattern.Replace('\\', '/');

        var sb = new StringBuilder();
        if (anchor) sb.Append('^');
        var i = 0;
        while (i < pattern.Length)
        {
            var c = pattern[i];
            if (c == '{')
            {
                // Find the matching close brace, accounting for nesting.
                var depth = 1;
                var j = i + 1;
                while (j < pattern.Length && depth > 0)
                {
                    if (pattern[j] == '{') depth++;
                    else if (pattern[j] == '}') depth--;
                    if (depth > 0) j++;
                }

                if (depth != 0)
                {
                    // Unbalanced brace — treat literally.
                    sb.Append(System.Text.RegularExpressions.Regex.Escape(c.ToString()));
                    i++;
                    continue;
                }

                var alternatives = SplitTopLevel(pattern.Substring(i + 1, j - i - 1));
                sb.Append("(?:");
                var first = true;
                foreach (var alt in alternatives)
                {
                    if (!first) sb.Append('|');
                    // Alternatives must stay unanchored — anchoring them
                    // (^...$) would make the group never match.
                    sb.Append(GlobToRegex(alt, anchor: false));
                    first = false;
                }
                sb.Append(')');
                i = j + 1;
            }
            else if (c == '[')
            {
                // Character class: [abc], [a-z], [!abc] (negated).
                var j = i + 1;
                if (j < pattern.Length && pattern[j] == ']') j++; // literal ']' as first char
                while (j < pattern.Length && pattern[j] != ']') j++;

                if (j >= pattern.Length)
                {
                    // Unterminated class — treat literally.
                    sb.Append(System.Text.RegularExpressions.Regex.Escape("["));
                    i++;
                    continue;
                }

                var inner = pattern.Substring(i + 1, j - i - 1);
                var negated = inner.StartsWith('!');
                if (negated) inner = inner[1..];

                sb.Append('[');
                if (negated) sb.Append('^');
                foreach (var ch in inner)
                {
                    if (ch is '\\' or ']' or '^' or '-') sb.Append('\\');
                    sb.Append(ch);
                }
                sb.Append(']');
                i = j + 1;
            }
            else if (c == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
            {
                sb.Append(".*");
                i += 2;
                // Consume one following separator so "**/" matches "x/" too.
                if (i < pattern.Length && IsSeparator(pattern[i])) i++;
            }
            else if (c == '*')
            {
                sb.Append("[^/\\\\]*");
                i++;
            }
            else if (c == '?')
            {
                sb.Append("[^/\\\\]");
                i++;
            }
            else
            {
                sb.Append(System.Text.RegularExpressions.Regex.Escape(c.ToString()));
                i++;
            }
        }

        if (anchor) sb.Append('$');
        return sb.ToString();
    }

    /// <summary>Splits a brace group's content on top-level commas.</summary>
    private static IEnumerable<string> SplitTopLevel(string inner)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < inner.Length; i++)
        {
            if (inner[i] == '{') depth++;
            else if (inner[i] == '}') depth--;
            else if (inner[i] == ',' && depth == 0)
            {
                yield return inner.Substring(start, i - start);
                start = i + 1;
            }
        }
        yield return inner.Substring(start);
    }

    private static bool IsSeparator(char c) => c == '/' || c == '\\';

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args)
    {
        if (args.Raw("pattern") is not { } pattern)
            return ToolDisplay.Generic(args);

        return Scope(args) is { } scope ? $"{pattern} ({scope})" : pattern;
    }

    /// <summary>Non-default search scope, e.g. <c>src/</c>.</summary>
    private string? Scope(ToolCallArguments args)
    {
        if (args.Path("path", _workspace.CurrentDirectory) is { } path && path != ".")
            return path.EndsWith('/') ? path : path + "/";

        return null;
    }

    /// <inheritdoc/>
    public override string FormatResult(object? result)
    {
        // Single console line: a comma-separated preview plus an overflow count.
        var str = result?.ToString() ?? "";
        if (str.StartsWith("[ERROR]") || str.StartsWith("[No files"))
            return str;

        var lines = str.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0)
            return "(no files)";

        const int preview = 10;
        var text = string.Join(", ", lines.Take(preview));

        if (lines.Length > preview)
            text += $" (+{lines.Length - preview} more files)";

        return text.Length > 240 ? text[..239] + "…" : text;
    }
}
