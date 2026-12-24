using System.Text;

namespace Altlas.Core;

/// <summary>
/// Directory layout for persisted sessions. Kept separate from <see cref="SessionStore"/> so
/// the encoding rules and category folders can be reused (and tested) without a store
/// instance.
/// </summary>
public static class SessionPaths
{
    /// <summary>
    /// Directory that stores main conversations, partitioned by workspace when one is given.
    /// </summary>
    public static string DefaultDirectory(string? workspaceDirectory = null)
        => BuildDirectory("sessions", workspaceDirectory);

    /// <summary>
    /// Directory that stores subagent run sessions, partitioned by workspace like
    /// <see cref="DefaultDirectory"/> but kept separate so subagent transcripts never
    /// mix with main conversations.
    /// </summary>
    public static string SubagentDirectory(string? workspaceDirectory = null)
        => BuildDirectory("subagents", workspaceDirectory);

    private static string BuildDirectory(string category, string? workspaceDirectory)
    {
        var root = AltlasPaths.Category(category);
        return workspaceDirectory is null
            ? root
            : Path.Combine(root, EncodeWorkspace(workspaceDirectory));
    }

    /// <summary>
    /// Encodes a workspace path into a name safe to use as a directory name on every
    /// platform: characters that cannot appear in a directory name are replaced with '-'.
    /// For example <c>D:\Projects\Altlas</c> becomes <c>D--Projects-Altlas</c>.
    /// </summary>
    public static string EncodeWorkspace(string path)
    {
        var sb = new StringBuilder(path.Length);
        foreach (var c in path)
        {
            sb.Append(IsDirectorySafe(c) ? c : '-');
        }

        // Trailing dots and spaces are invalid in directory names on Windows.
        var name = sb.ToString().TrimEnd('.', ' ');
        return string.IsNullOrEmpty(name) ? "root" : name;
    }

    private static bool IsDirectorySafe(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-';
}
