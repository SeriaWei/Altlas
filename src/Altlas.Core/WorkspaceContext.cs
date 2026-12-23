namespace Altlas.Core;

/// <summary>
/// Separates the two directory concepts the runtime needs:
/// <see cref="BaseWorkspace"/> is where the process started and where sessions are
/// partitioned; <see cref="CurrentDirectory"/> is where file and shell tools operate and
/// can be switched at run time (for example into a git worktree).
/// </summary>
/// <remarks>
/// Tools hold a reference to this object instead of a directory string, so switching the
/// directory takes effect immediately for every tool without rebuilding the tool list.
/// </remarks>
public sealed class WorkspaceContext
{
    private string _currentDirectory;

    public WorkspaceContext(string baseWorkspace)
    {
        BaseWorkspace = Normalize(baseWorkspace);
        _currentDirectory = BaseWorkspace;
    }

    /// <summary>Directory the process was started in; sessions are stored under it.</summary>
    public string BaseWorkspace { get; }

    /// <summary>Directory tools currently resolve relative paths against.</summary>
    public string CurrentDirectory => _currentDirectory;

    /// <summary>
    /// Shared read-before-edit state. Null for standalone tool instances that do not take
    /// part in an agent session; <c>ToolRegistry</c> enables it for the runtime tools.
    /// </summary>
    public FileReadTracker? FileReads { get; set; }

    /// <summary>Raised after <see cref="TrySet"/> changes the directory.</summary>
    public event Action<string>? Changed;

    /// <summary>
    /// Switches the current directory. Returns false (with an error) when the path is
    /// blank, does not exist, or cannot be normalized.
    /// </summary>
    public bool TrySet(string path, out string? error)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "The directory path is empty.";
            return false;
        }

        string normalized;
        try
        {
            normalized = Normalize(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Invalid directory path '{path}': {ex.Message}";
            return false;
        }

        if (!Directory.Exists(normalized))
        {
            error = $"Directory not found: {normalized}";
            return false;
        }

        if (string.Equals(normalized, _currentDirectory, StringComparison.Ordinal))
        {
            error = null;
            return true;
        }

        _currentDirectory = normalized;
        Changed?.Invoke(normalized);
        error = null;
        return true;
    }

    /// <summary>Resolves a path relative to <see cref="CurrentDirectory"/>; absolute paths are kept.</summary>
    public string Resolve(string path) =>
        Path.GetFullPath(Path.IsPathRooted(path)
            ? path
            : Path.Combine(_currentDirectory, path));

    /// <summary>True when <paramref name="path"/> lies at or below <see cref="BaseWorkspace"/>.</summary>
    public bool IsWithinBase(string path)
    {
        try
        {
            var full = Resolve(path);
            var prefix = BaseWorkspace.EndsWith(Path.DirectorySeparatorChar)
                ? BaseWorkspace
                : BaseWorkspace + Path.DirectorySeparatorChar;
            return string.Equals(full, BaseWorkspace, Comparison) ||
                   full.StartsWith(prefix, Comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static StringComparison Comparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Makes a path absolute and removes a trailing separator (except at a root).</summary>
    private static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            path = Environment.CurrentDirectory;

        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && full.Length > root.Length)
            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full.Length == 0 ? Path.GetFullPath(".") : full;
    }
}
