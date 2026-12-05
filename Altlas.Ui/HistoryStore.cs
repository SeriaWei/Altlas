namespace Altlas.Ui;

/// <summary>
/// Persistent command history stored in <c>~/.altlas/history</c>.
/// Consecutive duplicates are collapsed and the file is capped so it never grows unbounded.
/// </summary>
public sealed class HistoryStore
{
    private const int MaxEntries = 1000;

    private readonly List<string> _entries = new();
    private readonly string _path;

    public HistoryStore(string? path = null)
    {
        _path = path ?? DefaultPath();
        Load();
    }

    /// <summary>Absolute path of the history file.</summary>
    public string FilePath => _path;

    /// <summary>All entries, oldest first.</summary>
    public IReadOnlyList<string> Entries => _entries;

    public static string DefaultPath()
    {
        var home = Environment.GetEnvironmentVariable("ALTLAS_HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        return Path.Combine(home, ".altlas", "history");
    }

    public void Load()
    {
        _entries.Clear();

        try
        {
            if (!File.Exists(_path))
                return;

            foreach (var line in File.ReadLines(_path))
            {
                if (line.Length == 0)
                    continue;
                _entries.Add(line);
            }
        }
        catch (IOException)
        {
            // A corrupt or unreadable history file must never block startup.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Appends an entry (ignoring empty and immediately-repeated ones) and persists.</summary>
    public void Add(string entry)
    {
        if (string.IsNullOrWhiteSpace(entry))
            return;

        if (_entries.Count > 0 && _entries[^1] == entry)
            return;

        _entries.Add(entry);

        if (_entries.Count > MaxEntries)
            _entries.RemoveRange(0, _entries.Count - MaxEntries);

        Save();
    }

    public void Save()
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllLines(_path, _entries);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}