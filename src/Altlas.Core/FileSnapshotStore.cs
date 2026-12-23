using Altlas.Core.Logging;

namespace Altlas.Core;

/// <summary>
/// Keeps the pre-change contents of files touched by mutating tools so <c>/undo</c> can
/// roll a turn back. Snapshots are held in memory and capped, so a runaway agent can
/// never exhaust the process heap.
/// </summary>
public sealed class FileSnapshotStore
{
    /// <summary>Maximum bytes captured per turn.</summary>
    private const long MaxBytesPerTurn = 4 * 1024 * 1024;

    /// <summary>Maximum turns kept on the undo stack.</summary>
    private const int MaxTurns = 10;

    private readonly List<TurnSnapshots> _turns = new();
    private long _currentTurnBytes;

    /// <summary>True when at least one turn can be rolled back.</summary>
    public bool CanUndo => _turns.Count > 0 && _turns[^1].Files.Count > 0;

    /// <summary>Files that <c>/undo</c> would restore right now.</summary>
    public IReadOnlyList<string> UndoableFiles =>
        CanUndo ? _turns[^1].Files.Select(f => f.Path).ToList() : (IReadOnlyList<string>)Array.Empty<string>();

    /// <summary>Number of turns currently on the undo stack.</summary>
    public int UndoDepth => _turns.Count;

    /// <summary>
    /// Records the current contents of <paramref name="path"/> for the active turn.
    /// Missing files, unreadable files and oversized files are skipped silently.
    /// </summary>
    public void Capture(string path)
    {
        try
        {
            var turn = ActiveTurn();

            if (turn.Files.Any(f => f.Path == path))
                return;

            // A directory (for example the target of SwitchWorkingDirectory) is not a
            // file snapshot: recording it as "created" would make /undo try to delete it.
            if (Directory.Exists(path))
                return;

            if (!File.Exists(path))
            {
                turn.Files.Add(new FileSnapshot(path, Existed: false, Content: null));
                return;
            }

            var info = new FileInfo(path);
            if (_currentTurnBytes + info.Length > MaxBytesPerTurn)
            {
                // Skipping the snapshot means /undo cannot restore this file, so it is worth
                // saying rather than silently losing reversibility.
                Log.Warning("undo",
                    $"Snapshot of '{path}' skipped: the turn budget ({MaxBytesPerTurn / 1024 / 1024} MB) is exhausted");
                return;
            }

            var content = File.ReadAllText(path);
            _currentTurnBytes += info.Length;
            turn.Files.Add(new FileSnapshot(path, Existed: true, content));
        }
        catch (IOException ex)
        {
            // Never let snapshotting break a tool call.
            Log.Warning("undo", $"Could not snapshot '{path}'", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Warning("undo", $"No permission to snapshot '{path}'", ex);
        }
        catch (ArgumentException ex)
        {
            Log.Warning("undo", $"'{path}' is not a usable path for a snapshot", ex);
        }
    }

    /// <summary>Starts a new turn (called once per user message).</summary>
    public void BeginTurn()
    {
        _currentTurnBytes = 0;
        _turns.Add(new TurnSnapshots());

        while (_turns.Count > MaxTurns)
            _turns.RemoveAt(0);
    }

    /// <summary>
    /// Restores the files changed in the most recent turn.
    /// Returns the restored paths; an empty list means there was nothing to undo.
    /// </summary>
    public IReadOnlyList<string> UndoLastTurn()
    {
        if (!CanUndo)
            return Array.Empty<string>();

        var turn = _turns[^1];
        _turns.RemoveAt(_turns.Count - 1);

        var restored = new List<string>();
        var failed = new List<string>();

        foreach (var snapshot in turn.Files)
        {
            try
            {
                if (snapshot.Existed)
                    File.WriteAllText(snapshot.Path, snapshot.Content ?? string.Empty);
                else
                    File.Delete(snapshot.Path);

                restored.Add(snapshot.Path);
            }
            catch (IOException ex)
            {
                // Best effort: report what could not be restored.
                failed.Add(snapshot.Path);
                Log.Error("undo", $"Could not restore '{snapshot.Path}'", ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                failed.Add(snapshot.Path);
                Log.Error("undo", $"No permission to restore '{snapshot.Path}'", ex);
            }
        }

        Log.Info("undo",
            $"Undid the last turn: {restored.Count} file(s) restored" +
            (failed.Count > 0 ? $", {failed.Count} failed" : string.Empty));

        return restored;
    }

    /// <summary>Drops all snapshots (e.g. after <c>/clear</c>).</summary>
    public void Clear()
    {
        _turns.Clear();
        _currentTurnBytes = 0;
    }

    private TurnSnapshots ActiveTurn()
    {
        if (_turns.Count == 0)
        {
            _turns.Add(new TurnSnapshots());
            return _turns[^1];
        }

        return _turns[^1];
    }

    private sealed class TurnSnapshots
    {
        public List<FileSnapshot> Files { get; } = new();
    }

    private sealed record FileSnapshot(string Path, bool Existed, string? Content);
}