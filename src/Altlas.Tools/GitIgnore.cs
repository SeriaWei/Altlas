using System.Text.RegularExpressions;

namespace Altlas.Tools;

/// <summary>
/// Applies <c>.gitignore</c> files between the workspace root and a searched file, the
/// way ripgrep does by default: rules from outer files run first and nested files can
/// override them, and a later matching rule (<c>!</c> re-inclusion) wins.
/// </summary>
internal sealed class GitIgnoreFilter
{
    private readonly string _baseRoot;
    private readonly Dictionary<string, GitIgnoreFile?> _cache = new(PathComparer);

    public GitIgnoreFilter(string workspaceRoot, string searchRoot)
    {
        var workspace = Trim(Path.GetFullPath(workspaceRoot));
        var search = Trim(Path.GetFullPath(searchRoot));

        // Start at the enclosing repository root when there is one, so a search in a
        // subdirectory still honors the root .gitignore; otherwise use the workspace
        // root (or the explicit search root when searching outside the workspace).
        _baseRoot = FindGitRoot(search)
            ?? (IsUnder(search, workspace) ? workspace : search);
    }

    private static string? FindGitRoot(string start)
    {
        var current = start;
        while (!string.IsNullOrEmpty(current))
        {
            var dotGit = Path.Combine(current, ".git");
            if (Directory.Exists(dotGit) || File.Exists(dotGit))
                return current;

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, PathComparison))
                break;
            current = parent;
        }

        return null;
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>True when the file is excluded by any applicable .gitignore rule.</summary>
    public bool IsIgnored(string fullPath)
    {
        var path = Trim(Path.GetFullPath(fullPath));
        if (!IsUnder(path, _baseRoot))
            return false;

        var ignored = false;
        var dir = Path.GetDirectoryName(path) ?? _baseRoot;
        var chain = new List<string>();

        while (IsUnder(dir, _baseRoot))
        {
            chain.Add(dir);
            if (string.Equals(dir, _baseRoot, PathComparison))
                break;

            var parent = Path.GetDirectoryName(dir);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, dir, PathComparison))
                break;
            dir = parent;
        }

        chain.Reverse();
        foreach (var directory in chain)
        {
            if (Load(directory) is { } rules)
                ignored = rules.Apply(path, ignored);
        }

        return ignored;
    }

    private GitIgnoreFile? Load(string directory)
    {
        if (_cache.TryGetValue(directory, out var cached))
            return cached;

        GitIgnoreFile? file = null;
        var path = Path.Combine(directory, ".gitignore");
        try
        {
            if (File.Exists(path))
                file = GitIgnoreFile.Parse(directory, File.ReadLines(path), OperatingSystem.IsWindows());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            file = null;
        }

        _cache[directory] = file;
        return file;
    }

    private static bool IsUnder(string path, string root)
    {
        if (string.Equals(path, root, PathComparison))
            return true;

        var prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, PathComparison);
    }

    private static string Trim(string path) => Path.TrimEndingDirectorySeparator(path);
}

/// <summary>The parsed rules of one <c>.gitignore</c> file, relative to its directory.</summary>
internal sealed class GitIgnoreFile
{
    private readonly string _root;
    private readonly IReadOnlyList<Rule> _rules;

    private GitIgnoreFile(string root, IReadOnlyList<Rule> rules)
    {
        _root = root;
        _rules = rules;
    }

    public static GitIgnoreFile Parse(string root, IEnumerable<string> lines, bool ignoreCase)
    {
        var rules = new List<Rule>();
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            var negated = line.StartsWith('!');
            if (negated)
                line = line[1..];
            if (line.Length == 0)
                continue;

            var directoryOnly = line.EndsWith('/');
            if (directoryOnly)
                line = line.TrimEnd('/');
            if (line.Length == 0)
                continue;

            var anchored = line.StartsWith('/');
            if (anchored)
                line = line[1..];
            if (line.Length == 0)
                continue;

            var normalized = line.Replace('\\', '/');
            var hasSlash = normalized.Contains('/');
            var options = RegexOptions.Compiled |
                (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);

            try
            {
                rules.Add(new Rule(
                    new Regex(GlobTool.GlobToRegex(normalized), options),
                    negated, directoryOnly, anchored, hasSlash));
            }
            catch (ArgumentException)
            {
                // An unusable pattern must not break the whole search.
            }
        }

        return new GitIgnoreFile(root, rules);
    }

    /// <summary>Applies this file's rules in order to the running ignored state.</summary>
    public bool Apply(string fullPath, bool ignored)
    {
        var relative = Path.GetRelativePath(_root, fullPath).Replace('\\', '/');
        if (relative.StartsWith("../", StringComparison.Ordinal) || relative == "..")
            return ignored;

        foreach (var rule in _rules)
        {
            if (rule.Matches(relative))
                ignored = !rule.Negated;
        }

        return ignored;
    }

    private sealed record Rule(
        Regex Regex,
        bool Negated,
        bool DirectoryOnly,
        bool Anchored,
        bool HasSlash)
    {
        public bool Matches(string relativePath)
        {
            var parts = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                return false;

            if (!HasSlash)
            {
                if (Anchored)
                    return Regex.IsMatch(parts[0]);

                for (var i = 0; i < parts.Length; i++)
                {
                    // The final segment is a file in the filter; a trailing-slash rule
                    // only matches directory segments.
                    if (DirectoryOnly && i == parts.Length - 1)
                        continue;
                    if (Regex.IsMatch(parts[i]))
                        return true;
                }

                return false;
            }

            if (!DirectoryOnly && Regex.IsMatch(relativePath))
                return true;

            // A slash pattern can also name a directory; matching any ancestor directory
            // excludes everything beneath it.
            for (var i = parts.Length - 1; i > 0; i--)
            {
                var ancestor = string.Join('/', parts.Take(i));
                if (Regex.IsMatch(ancestor))
                    return true;
            }

            return false;
        }
    }
}

/// <summary>Small path checks shared by the search and listing tools.</summary>
internal static class SearchPathRules
{
    /// <summary>True when any segment of a relative path starts with '.' (hidden).</summary>
    public static bool HasHiddenSegment(string relativePath, bool allowGitDirectory = false)
    {
        foreach (var segment in relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment.Length == 0 || segment[0] != '.')
                continue;
            if (allowGitDirectory && string.Equals(segment, ".git", StringComparison.OrdinalIgnoreCase))
                continue;
            return true;
        }

        return false;
    }
}
