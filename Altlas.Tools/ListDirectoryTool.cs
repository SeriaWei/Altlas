using System.ComponentModel;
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
public sealed class ListDirectoryTool : ToolBase
{
    private readonly WorkspaceContext _workspace;

    public ListDirectoryTool(WorkspaceContext workspace) : base("ListDirectory", nameof(List))
    {
        _workspace = workspace;
    }

    public ListDirectoryTool(string workingDirectory) : this(new WorkspaceContext(workingDirectory)) { }

    [Description("List files and folders directly inside a directory (like ls).")]
    public Task<string> List(
        [Description("Directory to list. Default: '.'.")] string path = ".",
        [Description("Include hidden entries. Default: false.")] bool includeHidden = false,
        [Description("Max entries to return across files and directories. Default: 200.")] int maxEntries = 200)
    {
        var searchPath = _workspace.Resolve(path);

        // Accept a file as well: the parameter is described as a directory, but
        // pointing it at a file is a natural way to inspect one file, and the old
        // "Directory not found" error was misleading for a path that exists.
        var isSingleFile = File.Exists(searchPath);
        if (!isSingleFile && !Directory.Exists(searchPath))
            return Task.FromResult($"[ERROR] Path not found: {searchPath}");

        // maxEntries <= 0 would otherwise omit every entry and report an empty
        // listing, which reads as "this folder is empty" rather than as bad input.
        maxEntries = Math.Max(1, maxEntries);

        try
        {
            var directories = new List<string>();
            var files = new List<(string Name, long Size)>();
            var omittedDirs = 0;
            var omittedFiles = 0;

            if (isSingleFile)
            {
                var info = new FileInfo(searchPath);
                files.Add((info.Name, LengthOrZero(info)));
            }
            else
            {
                // Enumerate entries in one pass rather than via EnumerateDirectories +
                // EnumerateFiles: a single snapshot avoids the race between the two
                // calls, and filtering by name here keeps hidden-entry counting
                // correct (Windows does not set the Hidden attribute on ".git", so
                // relying on AttributesToSkip alone silently drops entries before they
                // are counted).
                var entries = Directory.GetFileSystemEntries(searchPath);
                Array.Sort(entries, StringComparer.OrdinalIgnoreCase);

                foreach (var entry in entries)
                {
                    var name = Path.GetFileName(entry);
                    if (!includeHidden && name.StartsWith('.'))
                        continue;

                    var isDir = IsDirectory(entry);
                    if (isDir)
                    {
                        if (directories.Count >= maxEntries)
                        {
                            omittedDirs++;
                            continue;
                        }
                        directories.Add(name + "/");
                        continue;
                    }

                    if (directories.Count + files.Count >= maxEntries)
                    {
                        omittedFiles++;
                        continue;
                    }

                    files.Add((name, LengthOrZero(new FileInfo(entry))));
                }
            }

            // entries was sorted by full path before iteration, and all entries
            // share the same parent prefix, so both lists are already in name
            // order - no second sort needed.

            var sb = new StringBuilder();
            sb.AppendLine($"Directory: {searchPath}");

            // Report the total, not just what fit: "Files (0)" next to a directory
            // full of files is indistinguishable from a genuinely empty folder.
            sb.AppendLine($"Subdirectories ({directories.Count + omittedDirs}):");
            if (directories.Count == 0)
                sb.AppendLine("  (none)");
            else
                foreach (var dir in directories)
                    sb.AppendLine($"  {dir}");

            sb.AppendLine($"Files ({files.Count + omittedFiles}):");
            if (files.Count == 0)
                sb.AppendLine("  (none)");
            else
                foreach (var (name, size) in files)
                    sb.AppendLine($"  {name}  ({FormatSize(size)})");

            if (omittedDirs > 0 || omittedFiles > 0)
            {
                var parts = new List<string>();
                if (omittedDirs > 0) parts.Add($"{omittedDirs} directories");
                if (omittedFiles > 0) parts.Add($"{omittedFiles} files");
                sb.AppendLine($"[{string.Join(" and ", parts)} omitted (maxEntries={maxEntries})]");
            }

            return Task.FromResult(sb.ToString().TrimEnd());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Task.FromResult($"[ERROR] List directory failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Directory check that tolerates an entry whose ACL blocks stat: such an entry is
    /// treated as a file rather than failing the whole listing. <c>GetFileSystemEntries</c>
    /// has no IgnoreInaccessible equivalent, so this stands in for it.
    /// </summary>
    private static bool IsDirectory(string path)
    {
        try
        {
            return Directory.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>File size, or 0 when the file vanished or is locked mid-enumeration.</summary>
    private static long LengthOrZero(FileInfo info)
    {
        try
        {
            return info.Length;
        }
        catch (IOException)
        {
            // Listing the name still carries value.
            return 0;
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
    public override string FormatCall(ToolCallArguments args) =>
        // The current directory is the whole point of the call only when it differs.
        args.Path("path", _workspace.CurrentDirectory) is { } path && path != "." ? path : string.Empty;

    /// <inheritdoc/>
    public override string FormatResult(object? result)
    {
        // Single console line: the directory path plus entry counts, matching the
        // compact-summary style of the Glob/Grep result formatting.
        var str = result?.ToString() ?? "";
        if (str.StartsWith("[ERROR]"))
            return str;

        var lines = str.Split('\n', StringSplitOptions.TrimEntries);
        var directory = lines.Length > 0 ? lines[0].Replace("Directory: ", "") : "?";

        var dirCount = lines.FirstOrDefault(l => l.StartsWith("Subdirectories ("))?
            .Replace("Subdirectories (", "").Replace("):", "") ?? "0";
        var fileCount = lines.FirstOrDefault(l => l.StartsWith("Files ("))?
            .Replace("Files (", "").Replace("):", "") ?? "0";
        var omitted = lines.FirstOrDefault(l => l.Contains("omitted")) ?? "";

        var text = $"{directory} — {dirCount} dirs, {fileCount} files";
        if (omitted.Length > 0)
            text += $" [{omitted.TrimStart('[', ' ').TrimEnd(']')}]";

        return text.Length > 240 ? text[..239] + "…" : text;
    }
}