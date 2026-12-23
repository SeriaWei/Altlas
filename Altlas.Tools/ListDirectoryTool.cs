using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Altlas.Core;

namespace Altlas.Tools;

/// <summary>
/// Lists directory contents with optional recursion, filtering, and sorting.
/// </summary>
public sealed class ListDirectoryTool : ToolBase
{
    private const int MaximumDepth = 20;
    private readonly WorkspaceContext _workspace;

    public ListDirectoryTool(WorkspaceContext workspace) : base("ListDirectory", nameof(List))
    {
        _workspace = workspace;
    }

    public ListDirectoryTool(string workingDirectory) : this(new WorkspaceContext(workingDirectory)) { }

    [Description("List files and folders in a directory as a Markdown table. Supports bounded recursion, last-modified times, per-folder child counts, sorting, and filters.")]
    public Task<string> List(
        [Description("Directory or file to list. Relative to the working directory or absolute. Default: '.'.")] string path = ".",
        [Description("Include hidden entries (dot-prefixed or marked Hidden). Default: false.")] bool includeHidden = false,
        [Description("Maximum matching entries to return across the whole listing. Default: 200.")] int maxEntries = 200,
        [Description("Recurse into subdirectories. Default: false.")] bool recursive = false,
        [Description("Maximum relative directory depth when recursive=true (1-20; root children are depth 1). Default: 3.")] int maxDepth = 3,
        [Description("Sort by 'name', 'type', 'size', or 'modified'. Default: 'name'. Directory sizes are not applicable and appear as a dash; descending reverses sort order.")] string sortBy = "name",
        [Description("Sort in descending order. Default: false.")] bool descending = false,
        [Description("Glob pattern matched against each entry name, e.g. '*.cs'. Default: '*'.")] string namePattern = "*",
        [Description("Entry type filter: 'all', 'files', or 'directories'. Default: 'all'. Directories are still traversed when filtering for files.")] string entryType = "all",
        [Description("Minimum file size in bytes; -1 disables this filter. Directories are not size-filtered. Default: -1.")] long minSizeBytes = -1,
        [Description("Maximum file size in bytes; -1 disables this filter. Directories are not size-filtered. Default: -1.")] long maxSizeBytes = -1,
        [Description("Include last-modified timestamps in the Markdown table. Default: true.")] bool includeModifiedTime = true)
    {
        var searchPath = _workspace.Resolve(path);
        var isSingleFile = File.Exists(searchPath);
        if (!isSingleFile && !Directory.Exists(searchPath))
            return Task.FromResult($"[ERROR] Path not found: {searchPath}");

        maxEntries = Math.Max(1, maxEntries);
        maxDepth = Math.Clamp(maxDepth, 1, MaximumDepth);
        sortBy = sortBy.Trim().ToLowerInvariant();
        entryType = entryType.Trim().ToLowerInvariant();
        namePattern = string.IsNullOrWhiteSpace(namePattern) ? "*" : namePattern;

        if (sortBy is not ("name" or "type" or "size" or "modified"))
            return Task.FromResult("[ERROR] sortBy must be one of: name, type, size, modified.");
        if (entryType is not ("all" or "files" or "directories"))
            return Task.FromResult("[ERROR] entryType must be one of: all, files, directories.");
        if (minSizeBytes < -1 || maxSizeBytes < -1)
            return Task.FromResult("[ERROR] Size filters must be -1 (disabled) or a non-negative byte count.");
        if (minSizeBytes >= 0 && maxSizeBytes >= 0 && minSizeBytes > maxSizeBytes)
            return Task.FromResult("[ERROR] minSizeBytes cannot be greater than maxSizeBytes.");

        try
        {
            var nameMatcher = GlobTool.CreatePathMatcher(namePattern, ignoreCase: true);

            if (isSingleFile)
            {
                var file = MakeEntry(searchPath, Path.GetDirectoryName(searchPath) ?? searchPath, isDirectory: false);
                var matches = Matches(file, nameMatcher, entryType, minSizeBytes, maxSizeBytes);
                return Task.FromResult(FormatSingleFile(searchPath, file, matches, includeModifiedTime));
            }

            // Keep a stable snapshot of the root entries for both accurate root counts and
            // recursive traversal. Nested folders are enumerated once for their child counts
            // and reused for recursion, where possible.
            var directChildren = ReadVisibleChildren(searchPath, searchPath, includeHidden);
            var allEntries = new List<Entry>();
            var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var visitedDirectories = new HashSet<string>(pathComparer)
            {
                Path.GetFullPath(searchPath),
            };

            void CollectChildren(int directoryDepth, IReadOnlyList<Entry> children)
            {
                foreach (var child in children)
                {
                    allEntries.Add(child);
                    if (!child.IsDirectory)
                        continue;

                    var childDepth = directoryDepth + 1;
                    var grandchildren = ReadVisibleChildren(child.FullPath, searchPath, includeHidden, ignoreErrors: true);
                    child.ChildDirectoryCount = grandchildren.Count(e => e.IsDirectory);
                    child.ChildFileCount = grandchildren.Count - child.ChildDirectoryCount;

                    if (recursive && childDepth < maxDepth)
                    {
                        var fullPath = Path.GetFullPath(child.FullPath);
                        if (visitedDirectories.Add(fullPath))
                            CollectChildren(childDepth, grandchildren);
                    }
                }
            }

            CollectChildren(0, directChildren);

            var matching = allEntries
                .Where(entry => Matches(entry, nameMatcher, entryType, minSizeBytes, maxSizeBytes))
                .ToList();
            matching.Sort((left, right) => CompareEntries(left, right, sortBy, descending));

            var shown = matching.Take(maxEntries).ToList();
            // Keep both entry kinds visible when a mixed result is capped. With a one-entry
            // cap, preserve the old preference for showing at least one file.
            var hasShownDirectory = shown.Any(entry => entry.IsDirectory);
            var hasShownFile = shown.Any(entry => !entry.IsDirectory);
            var hasMatchingDirectory = matching.Any(entry => entry.IsDirectory);
            var hasMatchingFile = matching.Any(entry => !entry.IsDirectory);
            if (maxEntries == 1 && hasMatchingFile && !hasShownFile)
                shown[0] = matching.First(entry => !entry.IsDirectory);
            else if (maxEntries > 1 && hasMatchingDirectory && hasMatchingFile)
            {
                if (!hasShownDirectory)
                    shown[^1] = matching.First(entry => entry.IsDirectory);
                else if (!hasShownFile)
                    shown[^1] = matching.First(entry => !entry.IsDirectory);
            }
            shown.Sort((left, right) => CompareEntries(left, right, sortBy, descending));

            var omittedDirectories = matching.Except(shown).Count(entry => entry.IsDirectory);
            var omittedFiles = matching.Except(shown).Count(entry => !entry.IsDirectory);
            var matchingDirectories = matching.Count(entry => entry.IsDirectory);
            var matchingFiles = matching.Count - matchingDirectories;
            var rootDirectories = directChildren.Count(entry => entry.IsDirectory);
            var rootFiles = directChildren.Count - rootDirectories;

            var sb = new StringBuilder();
            sb.AppendLine($"# Directory: {MarkdownCode(searchPath)}");
            sb.AppendLine();
            sb.AppendLine($"- Direct children: **{rootDirectories} directories**, **{rootFiles} files**");
            sb.AppendLine($"- Matching entries: **{matchingDirectories} directories**, **{matchingFiles} files** ({(recursive ? $"recursive, depth <= {maxDepth}" : "top level only")})");
            sb.AppendLine("- Directory child counts include visible immediate children before name/type/size filters.");
            if (minSizeBytes >= 0 || maxSizeBytes >= 0 || namePattern != "*" || entryType != "all")
                sb.AppendLine($"- Filters: name `{EscapeInline(namePattern)}`, type `{entryType}`, size {FormatRange(minSizeBytes, maxSizeBytes)}");
            sb.AppendLine($"- Showing: **{shown.Count} / {matching.Count}** (maxEntries={maxEntries}; sort={sortBy}{(descending ? ", descending" : "")})");
            sb.AppendLine();

            AppendTableHeader(sb, includeModifiedTime, includeChildren: true);
            if (shown.Count == 0)
            {
                sb.AppendLine(includeModifiedTime
                    ? "| — | — | — | — | — |"
                    : "| — | — | — | — |");
            }
            else
            {
                foreach (var entry in shown)
                    AppendEntryRow(sb, entry, includeModifiedTime, includeChildren: true);
            }

            if (omittedDirectories > 0 || omittedFiles > 0)
            {
                var parts = new List<string>();
                if (omittedDirectories > 0) parts.Add($"{omittedDirectories} directories");
                if (omittedFiles > 0) parts.Add($"{omittedFiles} files");
                sb.AppendLine();
                sb.AppendLine($"_{string.Join(" and ", parts)} omitted (maxEntries={maxEntries})._");
            }

            return Task.FromResult(sb.ToString().TrimEnd());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Task.FromResult($"[ERROR] List directory failed: {ex.Message}");
        }
    }

    private static string FormatSingleFile(string path, Entry entry, bool matches, bool includeModifiedTime)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# File: {MarkdownCode(path)}");
        sb.AppendLine();
        AppendTableHeader(sb, includeModifiedTime, includeChildren: false);
        if (matches)
            AppendEntryRow(sb, entry, includeModifiedTime, includeChildren: false);
        else
            sb.AppendLine(includeModifiedTime ? "| — | — | — | — |" : "| — | — | — |");
        if (!matches)
        {
            sb.AppendLine();
            sb.AppendLine("_No entry matched the requested filters._");
        }
        return sb.ToString().TrimEnd();
    }

    private static void AppendTableHeader(StringBuilder sb, bool includeModifiedTime, bool includeChildren)
    {
        sb.Append("| Path | Type | Size |");
        if (includeModifiedTime) sb.Append(" Last modified |");
        if (includeChildren) sb.Append(" Direct children |");
        sb.AppendLine();
        sb.Append("|---|---|---:|");
        if (includeModifiedTime) sb.Append("---|");
        if (includeChildren) sb.Append("---|");
        sb.AppendLine();
    }

    private static void AppendEntryRow(StringBuilder sb, Entry entry, bool includeModifiedTime, bool includeChildren)
    {
        sb.Append("| ").Append(EscapeCell(entry.RelativePath)).Append(" | ")
            .Append(entry.IsDirectory ? "Directory" : "File").Append(" | ")
            .Append(entry.SizeBytes is { } size ? FormatSize(size) : "—").Append(" |");
        if (includeModifiedTime)
            sb.Append(' ').Append(entry.LastModified is { } modified ? FormatTime(modified) : "—").Append(" |");
        if (includeChildren)
        {
            var contents = entry.IsDirectory
                ? $"{entry.ChildDirectoryCount} dirs, {entry.ChildFileCount} files"
                : "—";
            sb.Append(' ').Append(contents).Append(" |");
        }
        sb.AppendLine();
    }

    private static bool Matches(
        Entry entry,
        Func<string, bool> nameMatcher,
        string entryType,
        long minSizeBytes,
        long maxSizeBytes)
    {
        if (!nameMatcher(entry.Name))
            return false;
        if (entryType == "files" && entry.IsDirectory || entryType == "directories" && !entry.IsDirectory)
            return false;
        if (!entry.IsDirectory && minSizeBytes >= 0 && (entry.SizeBytes ?? 0) < minSizeBytes)
            return false;
        if (!entry.IsDirectory && maxSizeBytes >= 0 && (entry.SizeBytes ?? 0) > maxSizeBytes)
            return false;
        return true;
    }

    private static int CompareEntries(Entry left, Entry right, string sortBy, bool descending)
    {
        var primary = sortBy switch
        {
            "type" => CompareTypes(left, right),
            "size" => Nullable.Compare(left.SizeBytes, right.SizeBytes),
            "modified" => Nullable.Compare(left.LastModified, right.LastModified),
            _ => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name),
        };

        if (primary != 0)
            return descending ? -primary : primary;

        var byName = StringComparer.OrdinalIgnoreCase.Compare(left.RelativePath, right.RelativePath);
        return byName != 0 ? byName : StringComparer.Ordinal.Compare(left.RelativePath, right.RelativePath);
    }

    private static int CompareTypes(Entry left, Entry right) =>
        left.IsDirectory == right.IsDirectory ? 0 : left.IsDirectory ? -1 : 1;

    private static List<Entry> ReadVisibleChildren(
        string directory,
        string root,
        bool includeHidden,
        bool ignoreErrors = false)
    {
        try
        {
            var paths = Directory.GetFileSystemEntries(directory);
            Array.Sort(paths, (left, right) =>
            {
                var result = StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(left), Path.GetFileName(right));
                return result != 0 ? result : StringComparer.Ordinal.Compare(left, right);
            });

            var entries = new List<Entry>(paths.Length);
            foreach (var entryPath in paths)
            {
                var name = Path.GetFileName(entryPath);
                if (!includeHidden && IsHidden(entryPath, name))
                    continue;
                entries.Add(MakeEntry(entryPath, root, IsDirectory(entryPath)));
            }
            return entries;
        }
        catch (Exception ex) when (ignoreErrors && ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return [];
        }
    }

    private static Entry MakeEntry(string fullPath, string root, bool isDirectory)
    {
        var name = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var relativePath = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
        if (isDirectory)
            relativePath = relativePath.TrimEnd('/') + "/";

        return new Entry
        {
            FullPath = fullPath,
            Name = name,
            RelativePath = relativePath,
            IsDirectory = isDirectory,
            SizeBytes = isDirectory ? null : LengthOrNull(new FileInfo(fullPath)),
            LastModified = ReadLastModified(fullPath, isDirectory),
        };
    }

    private static DateTime? ReadLastModified(string path, bool isDirectory)
    {
        try
        {
            FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
            info.Refresh();
            return info.Exists ? info.LastWriteTime : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static long? LengthOrNull(FileInfo info)
    {
        try
        {
            info.Refresh();
            return info.Exists ? info.Length : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Hidden means dot-prefixed or marked Hidden by the filesystem.</summary>
    private static bool IsHidden(string path, string name)
    {
        if (name.StartsWith('.'))
            return true;

        try
        {
            return (File.GetAttributes(path) & FileAttributes.Hidden) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsDirectory(string path)
    {
        try
        {
            return Directory.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static string FormatRange(long min, long max) =>
        min < 0 && max < 0 ? "any" : min < 0 ? $"≤ {max} B" : max < 0 ? $"≥ {min} B" : $"{min}–{max} B";

    private static string FormatTime(DateTime time) => time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static string MarkdownCode(string value)
    {
        var text = value.Replace('\r', ' ').Replace('\n', ' ');
        var longestRun = Regex.Matches(text, "`+").Select(match => match.Length).DefaultIfEmpty(0).Max();
        var delimiter = new string('`', longestRun + 1);
        if (text.StartsWith('`') || text.EndsWith('`') || text.StartsWith(' ') || text.EndsWith(' '))
            text = $" {text} ";
        return delimiter + text + delimiter;
    }

    private static string EscapeInline(string value) => value.Replace("`", "\\`").Replace("\r", " ").Replace("\n", " ");

    private static string EscapeCell(string value) =>
        value.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");

    /// <summary>Formats a byte count for human display (B, KB, MB, GB).</summary>
    internal static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F1} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):F1} GB",
    };

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args)
    {
        var parts = new List<string>();
        var path = args.Path("path", _workspace.CurrentDirectory);
        if (path is not null && path != ".")
            parts.Add(path);

        if (args.Flag("recursive"))
            parts.Add($"recursive depth={args.Int("maxDepth") ?? 3}");
        var pattern = args.Raw("namePattern");
        if (!string.IsNullOrWhiteSpace(pattern) && pattern != "*")
            parts.Add($"name={pattern}");
        var type = args.Raw("entryType");
        if (!string.IsNullOrWhiteSpace(type) && type != "all")
            parts.Add($"type={type}");
        var sortBy = args.Raw("sortBy");
        if (!string.IsNullOrWhiteSpace(sortBy) && sortBy != "name")
            parts.Add($"sort={sortBy}{(args.Flag("descending") ? " desc" : "")}");
        if (args.Raw("minSizeBytes") is { } min && min != "-1")
            parts.Add($"min={min}B");
        if (args.Raw("maxSizeBytes") is { } max && max != "-1")
            parts.Add($"max={max}B");

        return string.Join(" ", parts);
    }

    /// <inheritdoc/>
    public override string FormatResult(object? result)
    {
        var str = result?.ToString() ?? "";
        if (str.StartsWith("[ERROR]", StringComparison.Ordinal))
            return str;

        var lines = str.Split('\n', StringSplitOptions.TrimEntries);
        if (lines.Length == 0)
            return string.Empty;

        if (lines[0].StartsWith("# File: ", StringComparison.Ordinal) || lines[0].StartsWith("File: ", StringComparison.Ordinal))
        {
            var filePath = lines[0].Replace("# File: ", "", StringComparison.Ordinal).Replace("File: ", "", StringComparison.Ordinal).Trim('`');
            return Clip(filePath);
        }

        var directoryLine = lines.FirstOrDefault(line => line.StartsWith("# Directory: ", StringComparison.Ordinal))
            ?? lines.FirstOrDefault(line => line.StartsWith("Directory: ", StringComparison.Ordinal));
        var directory = directoryLine?.Replace("# Directory: ", "", StringComparison.Ordinal)
            .Replace("Directory: ", "", StringComparison.Ordinal).Trim('`') ?? "?";

        var directChildren = lines.FirstOrDefault(line => line.StartsWith("- Direct children: ", StringComparison.Ordinal));
        string dirCount;
        string fileCount;
        if (directChildren is not null)
        {
            var counts = Regex.Match(directChildren, @"\*\*(\d+) directories\*\*, \*\*(\d+) files\*\*");
            dirCount = counts.Success ? counts.Groups[1].Value : "0";
            fileCount = counts.Success ? counts.Groups[2].Value : "0";
        }
        else
        {
            dirCount = lines.FirstOrDefault(line => line.StartsWith("Subdirectories (", StringComparison.Ordinal))?
                .Replace("Subdirectories (", "", StringComparison.Ordinal).Replace("):", "", StringComparison.Ordinal) ?? "0";
            fileCount = lines.FirstOrDefault(line => line.StartsWith("Files (", StringComparison.Ordinal))?
                .Replace("Files (", "", StringComparison.Ordinal).Replace("):", "", StringComparison.Ordinal) ?? "0";
        }

        var text = $"{directory} — {dirCount} dirs, {fileCount} files";
        var omitted = lines.FirstOrDefault(line => line.Contains("omitted", StringComparison.OrdinalIgnoreCase));
        if (omitted is not null)
            text += $" [{omitted.Trim('_', '*', ' ', '[', ']')}]";
        return Clip(text);
    }

    private static string Clip(string text) => text.Length > 240 ? text[..239] + "…" : text;

    private sealed class Entry
    {
        public required string FullPath { get; init; }
        public required string Name { get; init; }
        public required string RelativePath { get; init; }
        public required bool IsDirectory { get; init; }
        public long? SizeBytes { get; init; }
        public DateTime? LastModified { get; init; }
        public int ChildDirectoryCount { get; set; }
        public int ChildFileCount { get; set; }
    }
}
