namespace Altlas.Core;

/// <summary>
/// Remembers the files the agent has read in the current session so edits can refuse to
/// touch a file the model has not inspected, or one that changed on disk since it was read.
/// </summary>
/// <remarks>
/// State is keyed by the normalized full path and stores the file's size and last-write
/// timestamp. ReadFile records a file after a successful read; Write/Edit/Patch check it
/// before changing an existing file and refresh it after a successful change.
/// </remarks>
public sealed class FileReadTracker
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Stamp> _files = new(PathComparer);

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Records the current on-disk state of a file as read by the model.</summary>
    public void Record(string fullPath)
    {
        var normalized = Normalize(fullPath);
        if (TryStamp(normalized, out var stamp))
        {
            lock (_gate)
                _files[normalized] = stamp;
        }
    }

    /// <summary>
    /// Returns an error message when <paramref name="fullPath"/> exists but was not read in
    /// this session, or was changed on disk since the last read. Returns null when the file
    /// may be modified (including when it does not exist yet, so a new file can be created).
    /// </summary>
    public string? CheckCanModify(string fullPath)
    {
        var normalized = Normalize(fullPath);
        if (!File.Exists(normalized))
            return null;

        if (!TryStamp(normalized, out var current))
            return $"[ERROR] Could not inspect {normalized} before modifying it.";

        lock (_gate)
        {
            if (!_files.TryGetValue(normalized, out var read))
            {
                return $"[ERROR] File has not been read in this session: {normalized}. " +
                       "Use ReadFile to inspect it before editing or overwriting it.";
            }

            if (read != current)
            {
                return $"[ERROR] File changed since it was last read: {normalized}. " +
                       "Read it again before editing or overwriting it.";
            }
        }

        return null;
    }

    /// <summary>Forgets every tracked file, e.g. when starting or resuming another session.</summary>
    public void Clear()
    {
        lock (_gate)
            _files.Clear();
    }

    private static bool TryStamp(string fullPath, out Stamp stamp)
    {
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                stamp = default;
                return false;
            }

            stamp = new Stamp(info.LastWriteTimeUtc.Ticks, info.Length);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            stamp = default;
            return false;
        }
    }

    private static string Normalize(string fullPath)
    {
        try
        {
            return Path.GetFullPath(fullPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return fullPath;
        }
    }

    private readonly record struct Stamp(long ModifiedTicks, long Length);
}
