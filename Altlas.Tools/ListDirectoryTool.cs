using System.Text;
using Altlas.Core;

namespace Altlas.Tools;

/// <summary>
/// Lists the files and subdirectories of a single directory (like <c>ls</c>).
/// </summary>
/// <remarks>
/// Complements <see cref="GlobTool"/>, which searches recursively by pattern: this tool
/// answers "what is directly inside this folder?" in one call, without pattern matching.
/// </remarks>
public sealed class ListDirectoryTool : IToolFormatter
{
    private readonly string _workingDirectory;

    public ListDirectoryTool(string workingDirectory)
    {
        _workingDirectory = workingDirectory;
    }

    /// <summary>
    /// Lists the files and subdirectories of a directory.
    /// </summary>
    /// <param name="path">Directory to list, relative to the working directory or absolute. Defaults to "." (the working directory).</param>
    /// <param name="includeHidden">Whether to include hidden entries (names starting with '.'). Defaults to false.</param>
    /// <param name="maxEntries">Maximum number of entries to return. Defaults to 200. Larger directories report how many were omitted.</param>
    public Task<string> List(
        string path = ".",
        bool includeHidden = false,
        int maxEntries = 200)
    {
        var searchPath = Path.IsPathRooted(path)
            ? path
            : Path.Combine(_workingDirectory, path);

        if (!Directory.Exists(searchPath))
            return Task.FromResult($"[ERROR] Directory not found: {searchPath}");

        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = true,
                AttributesToSkip = includeHidden ? 0 : FileAttributes.Hidden,
            };

            var directories = new List<string>();
            var files = new List<(string Name, long Size)>();
            var omitted = 0;

            foreach (var dir in Directory.EnumerateDirectories(searchPath, "*", options))
            {
                var name = Path.GetFileName(dir);
                if (!includeHidden && name.StartsWith('.'))
                    continue;

                if (directories.Count + files.Count >= maxEntries)
                {
                    omitted++;
                    continue;
                }

                directories.Add(name + "/");
            }

            foreach (var file in Directory.EnumerateFiles(searchPath, "*", options))
            {
                var name = Path.GetFileName(file);
                if (!includeHidden && name.StartsWith('.'))
                    continue;

                if (directories.Count + files.Count >= maxEntries)
                {
                    omitted++;
                    continue;
                }

                long size;
                try
                {
                    size = new FileInfo(file).Length;
                }
                catch (IOException)
                {
                    // File vanished or is locked; listing the name still carries value.
                    size = 0;
                }

                files.Add((name, size));
            }

            directories.Sort(StringComparer.OrdinalIgnoreCase);
            files.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

            var sb = new StringBuilder();
            sb.AppendLine($"Directory: {searchPath}");
            sb.AppendLine($"Subdirectories ({directories.Count}):");
            if (directories.Count == 0)
                sb.AppendLine("  (none)");
            else
                foreach (var dir in directories)
                    sb.AppendLine($"  {dir}");

            sb.AppendLine($"Files ({files.Count}):");
            if (files.Count == 0)
                sb.AppendLine("  (none)");
            else
                foreach (var (name, size) in files)
                    sb.AppendLine($"  {name}  ({FormatSize(size)})");

            if (omitted > 0)
                sb.AppendLine($"[{omitted} more entries omitted (maxEntries={maxEntries})]");

            return Task.FromResult(sb.ToString().TrimEnd());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Task.FromResult($"[ERROR] List directory failed: {ex.Message}");
        }
    }

    /// <summary>Formats a byte count for human display (B, KB, MB, GB).</summary>
    internal static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F1} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):F1} GB",
    };

    /// <inheritdoc/>
    public string FormatResult(object? result)
    {
        // Single console line: the directory path plus entry counts, matching the
        // compact-summary style of the Glob/Grep formatters.
        var str = result?.ToString() ?? "";
        if (str.StartsWith("[ERROR]"))
            return str;

        var lines = str.Split('\n', StringSplitOptions.TrimEntries);
        var directory = lines.Length > 0 ? lines[0].Replace("Directory: ", "") : "?";

        var dirCount = lines.FirstOrDefault(l => l.StartsWith("Subdirectories ("))?
            .Replace("Subdirectories (", "").Replace("):", "") ?? "0";
        var fileCount = lines.FirstOrDefault(l => l.StartsWith("Files ("))?
            .Replace("Files (", "").Replace("):", "") ?? "0";
        var omitted = lines.FirstOrDefault(l => l.Contains("more entries omitted")) ?? "";

        var text = $"{directory} — {dirCount} dirs, {fileCount} files";
        if (omitted.Length > 0)
            text += $" [{omitted.TrimStart('[', ' ').TrimEnd(']')}]";

        return text.Length > 240 ? text[..239] + "…" : text;
    }
}