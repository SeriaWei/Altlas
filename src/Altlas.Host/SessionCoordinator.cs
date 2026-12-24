using Altlas.Core;
using Altlas.Core.Logging;

namespace Altlas.Host;

/// <summary>
/// Owns the current session id, the binding between that id and the log file, and the
/// save/resume file operations. The runtime still owns the in-memory <see cref="SessionManager"/>
/// and the engine rebuild; this only centralizes persistence and identity.
/// </summary>
public sealed class SessionCoordinator
{
    private readonly SessionStore _store;
    private readonly string _baseWorkspace;

    public SessionCoordinator(SessionStore store, string baseWorkspace)
    {
        _store = store;
        _baseWorkspace = baseWorkspace;
    }

    /// <summary>Id of the session currently in memory, or null before one is adopted.</summary>
    public string? SessionId { get; private set; }

    /// <summary>
    /// Picks the id for a session that is about to start and points the log at it. A blank
    /// request starts a fresh id; otherwise the caller's id is adopted. Both paths leave the
    /// log file and the session agreeing on one name.
    /// </summary>
    public string Adopt(string? requestedId)
    {
        var id = string.IsNullOrWhiteSpace(requestedId) ? SessionStore.NewSessionId() : requestedId.Trim();
        AdoptId(id, announceStart: true);
        return id;
    }

    /// <summary>Adopts a session that is being resumed, so new log entries land in its file.</summary>
    public void Use(string id) => AdoptId(id, announceStart: false);

    private void AdoptId(string id, bool announceStart)
    {
        SessionId = id;
        Log.UseRunId(id);

        if (announceStart)
            Log.Info("session", $"Session '{id}' started; logging to '{id}.log'");
    }

    /// <summary>Loads a persisted session, or null when the id is unknown or unreadable.</summary>
    public LoadedSession? Load(
        string id,
        double compressionThreshold,
        int maxContextTokens,
        string modelId)
        => _store.LoadWithMetadata(id, compressionThreshold, maxContextTokens, modelId);

    /// <summary>
    /// Persists the session and returns the id written. A checkpoint is mid-turn persistence:
    /// it logs at Debug and skips pruning so it never scans every session file.
    /// </summary>
    public string Save(
        SessionManager session,
        string currentDirectory,
        string? id = null,
        bool checkpoint = false)
    {
        var saved = _store.Save(
            session,
            id ?? SessionId,
            _baseWorkspace,
            currentDirectory,
            checkpoint: checkpoint,
            prune: !checkpoint);

        // An explicit id overrides the one the session started with; the log follows it so
        // the two still agree on one name.
        if (!string.Equals(saved, SessionId, StringComparison.Ordinal))
            Log.UseRunId(saved);

        SessionId = saved;

        if (checkpoint)
        {
            Log.Debug("session",
                $"Session checkpoint '{SessionId}': {session.OriginalHistory.Count} message(s), " +
                $"{session.Transcript.Count} transcript event(s)");
        }
        else
        {
            Log.Info("session",
                $"Session saved as '{SessionId}': {session.OriginalHistory.Count} message(s), " +
                $"cwd '{currentDirectory}'");
        }

        return saved;
    }
}
