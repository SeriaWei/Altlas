using System.Text;

namespace Altlas.Core;

/// <summary>
/// Loads project-level agent instructions from AGENTS.md files.
///
/// Discovery follows the common convention used by Claude Code, Codex CLI, and similar tools:
/// starting from the working directory, walk up the directory tree to the drive/root,
/// collecting every AGENTS.md found. Files closer to the working directory are appended
/// last, so their instructions take precedence over ancestor directories.
/// </summary>
public static class AgentsMdLoader
{
    /// <summary>Maximum bytes read from a single AGENTS.md file.</summary>
    private const int MaxFileBytes = 32 * 1024;

    /// <summary>Maximum bytes of concatenated instructions sent to the LLM.</summary>
    private const int MaxTotalBytes = 64 * 1024;

    /// <summary>
    /// Loads AGENTS.md instructions for the given working directory.
    /// Returns an empty string when no file is found or it cannot be read.
    /// </summary>
    public static string LoadInstructions(string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
            return string.Empty;

        try
        {
            var dir = new DirectoryInfo(Path.GetFullPath(workingDirectory));

            // Collect AGENTS.md paths from the filesystem root down to the working directory.
            var paths = new List<string>();
            while (dir is not null)
            {
                paths.Add(Path.Combine(dir.FullName, "AGENTS.md"));
                dir = dir.Parent;
            }
            paths.Reverse(); // root first, working directory last (closest wins)

            var sb = new StringBuilder();
            foreach (var path in paths)
            {
                if (sb.Length >= MaxTotalBytes) break;

                var content = ReadCapped(path, MaxFileBytes);
                if (content is null) continue;

                sb.Append(content);
                sb.Append('\n');
            }

            return sb.ToString().TrimEnd();
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or
                  ArgumentException or PathTooLongException or NotSupportedException)
        {
            // A bad working directory path shouldn't kill the agent session.
            return string.Empty;
        }
    }

    /// <summary>
    /// Loads AGENTS.md instructions and also reports what was found, for status display.
    /// </summary>
    public static AgentsMdReport LoadReport(string workingDirectory)
    {
        var instructions = LoadInstructions(workingDirectory);

        if (string.IsNullOrEmpty(instructions))
            return new AgentsMdReport(false, 0, 0, Array.Empty<string>());

        var paths = new List<string>();
        try
        {
            if (!string.IsNullOrWhiteSpace(workingDirectory))
            {
                var dir = new DirectoryInfo(Path.GetFullPath(workingDirectory));
                while (dir is not null)
                {
                    var candidate = Path.Combine(dir.FullName, "AGENTS.md");
                    if (File.Exists(candidate))
                        paths.Add(candidate);
                    dir = dir.Parent;
                }
            }
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or
                  ArgumentException or PathTooLongException or NotSupportedException)
        {
        }

        return new AgentsMdReport(true, paths.Count, instructions.Length, paths);
    }

    /// <summary>
    /// Reads a file, truncating it if it exceeds <paramref name="maxBytes"/>.
    /// Returns null if the file is missing or unreadable.
    /// </summary>
    private static string? ReadCapped(string path, int maxBytes)
    {
        try
        {
            if (!File.Exists(path)) return null;

            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0) return string.Empty;

            var text = bytes.Length > maxBytes
                ? Encoding.UTF8.GetString(bytes, 0, maxBytes)
                : Encoding.UTF8.GetString(bytes);

            if (bytes.Length > maxBytes)
            {
                text += $"\n[...truncated: {path} exceeds the {maxBytes / 1024} KB limit...]";
            }

            return text.TrimEnd() + "\n\n";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>What <see cref="AgentsMdLoader.LoadReport"/> found.</summary>
/// <param name="Found">True when at least one AGENTS.md contributed instructions.</param>
/// <param name="FileCount">Number of files loaded.</param>
/// <param name="Characters">Total characters of instructions.</param>
/// <param name="Paths">Absolute paths, outermost first.</param>
public sealed record AgentsMdReport(
    bool Found,
    int FileCount,
    int Characters,
    IReadOnlyList<string> Paths);
