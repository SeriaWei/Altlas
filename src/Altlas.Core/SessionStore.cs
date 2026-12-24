using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Altlas.Core.Logging;

namespace Altlas.Core;

/// <summary>Metadata about a persisted session.</summary>
/// <param name="Id">Session identifier (also the file name without extension).</param>
/// <param name="FilePath">Absolute path of the JSONL file.</param>
/// <param name="CreatedUtc">When the session was first saved.</param>
/// <param name="UpdatedUtc">When it was last saved.</param>
/// <param name="MessageCount">Number of stored messages.</param>
/// <param name="Title">First user message, truncated.</param>
/// <param name="IsCompacted">True when the session carries a compaction summary.</param>
public sealed record SessionInfo(
    string Id,
    string FilePath,
    DateTime CreatedUtc,
    DateTime UpdatedUtc,
    int MessageCount,
    string Title,
    bool IsCompacted = false,
    string? BaseWorkspace = null,
    string? CurrentDirectory = null)
{
    /// <summary>
    /// Directory to switch back to on resume: the session's recorded working directory
    /// when it still exists, otherwise the base workspace. Null for legacy sessions.
    /// </summary>
    public string? ResumeDirectory =>
        CurrentDirectory is { Length: > 0 } && Directory.Exists(CurrentDirectory)
            ? CurrentDirectory
            : BaseWorkspace;
}

/// <summary>A loaded session plus the directories it was saved with.</summary>
/// <param name="Session">Restored conversation.</param>
/// <param name="BaseWorkspace">Base workspace recorded in the file, or null for legacy files.</param>
/// <param name="CurrentDirectory">Working directory recorded in the file, or null for legacy files.</param>
public sealed record LoadedSession(
    SessionManager Session,
    string? BaseWorkspace,
    string? CurrentDirectory);

/// <summary>A todo item as stored in a session file.</summary>
/// <param name="Id">Item id.</param>
/// <param name="Content">Task text.</param>
/// <param name="Status">pending / in_progress / completed.</param>
/// <param name="ActiveForm">Optional in-progress wording.</param>
public sealed record SessionTodo(string Id, string Content, string Status, string? ActiveForm = null);

/// <summary>
/// Persists conversations to <c>~/.altlas/sessions/&lt;workspace&gt;/&lt;id&gt;.jsonl</c> so a session can be
/// resumed after the process exits. Sessions are partitioned by workspace directory so
/// conversations from different projects never mix. One JSON object per line keeps files
/// append-friendly and readable by other tools.
/// </summary>
public sealed class SessionStore
{
    private const int MaxTitleLength = 60;
    private const int MaxSessions = 50;

    private readonly string _directory;
    private readonly object _gate = new();
    private readonly Dictionary<string, PersistedState> _states = new(StringComparer.Ordinal);

    /// <summary>
    /// What has already been appended to a session's file, so a save only writes the
    /// delta instead of rewriting the whole conversation. Rebuilt by scanning the file
    /// when this store has not seen it yet (a resume in a new process) or when the file
    /// was changed outside the store.
    /// </summary>
    private sealed class PersistedState
    {
        public bool Exists;
        public int MessageCount;
        public int EventCount;
        public string? CompactionKey;
        public string? TodosKey;
        public bool HeaderWritten;
        public string? BaseWorkspace;
        public string? CurrentDirectory;
        public long FileLength;
    }

    /// <param name="directory">Explicit session directory (tests); overrides the default.</param>
    /// <param name="workspaceDirectory">Workspace whose sessions are stored; encoded into the default directory.</param>
    public SessionStore(string? directory = null, string? workspaceDirectory = null)
    {
        _directory = directory ?? SessionPaths.DefaultDirectory(workspaceDirectory);
    }

    /// <summary>Absolute path of the session directory.</summary>
    public string DirectoryPath => _directory;

    /// <summary>Directory that stores main conversations, partitioned by workspace.</summary>
    public static string DefaultDirectory(string? workspaceDirectory = null)
        => SessionPaths.DefaultDirectory(workspaceDirectory);

    /// <summary>
    /// Directory that stores subagent run sessions, partitioned by workspace like
    /// <see cref="DefaultDirectory"/> but kept separate so subagent transcripts never
    /// mix with main conversations.
    /// </summary>
    public static string SubagentDirectory(string? workspaceDirectory = null)
        => SessionPaths.SubagentDirectory(workspaceDirectory);

    /// <summary>Encodes a workspace path into a directory-name-safe token.</summary>
    public static string EncodeWorkspace(string path) => SessionPaths.EncodeWorkspace(path);

    /// <summary>
    /// Writes the session to disk and returns its id. Only what changed since the last
    /// save is appended to the JSONL file; the file is rewritten atomically only when it
    /// does not exist yet or the in-memory session shrank below what the file holds.
    /// </summary>
    /// <param name="session">Session to persist.</param>
    /// <param name="id">Existing id to overwrite, or null to create a new one.</param>
    /// <param name="baseWorkspace">Base workspace to record, or null to omit the header.</param>
    /// <param name="currentDirectory">Working directory to record, or null to omit.</param>
    /// <param name="checkpoint">
    /// True for a mid-turn checkpoint: the appended lines are flushed to the OS but not
    /// fsynced, since a killed process already keeps OS-buffered writes and checkpoints
    /// happen after every tool call.
    /// </param>
    /// <param name="prune">False for checkpoints, which must not scan every session file.</param>
    /// <returns>The session id.</returns>
    public string Save(
        SessionManager session,
        string? id = null,
        string? baseWorkspace = null,
        string? currentDirectory = null,
        bool checkpoint = false,
        bool prune = true)
    {
        lock (_gate)
        {
            var sessionId = string.IsNullOrWhiteSpace(id) ? NewSessionId() : id!;
            var now = DateTime.UtcNow;

            System.IO.Directory.CreateDirectory(_directory);

            var path = Path.Combine(_directory, sessionId + ".jsonl");
            var state = LoadState(sessionId, path);

            var history = session.OriginalHistory;
            var transcript = session.Transcript;
            var todoItems = session.Todos.Snapshot.Items;
            var todoEntries = SessionRecord.ToStoredTodos(todoItems);
            var todosKey = SessionRecord.TodosKeyOf(todoEntries);
            var summary = session.CompressionSummary is { Length: > 0 } s ? s : null;
            var compactionKey = summary is null
                ? null
                : SessionRecord.CompactionKeyOf(summary, session.CompactionThrough, session.CompressionCount);

            // Appending only works while the in-memory session still contains everything
            // the file already holds. History can shrink (Clear, Restore to an earlier
            // state), and a save after that has to replace the file in one step instead.
            var canAppend = state.Exists &&
                history.Count >= state.MessageCount &&
                transcript.Count >= state.EventCount;

            var appended = 0;
            var rewritten = !canAppend;

            if (rewritten)
            {
                WriteFull(session, path, now, baseWorkspace, currentDirectory);
                state = new PersistedState
                {
                    Exists = true,
                    MessageCount = history.Count,
                    EventCount = transcript.Count,
                    CompactionKey = compactionKey,
                    TodosKey = todosKey,
                    HeaderWritten = baseWorkspace is not null || currentDirectory is not null,
                    BaseWorkspace = baseWorkspace,
                    CurrentDirectory = currentDirectory,
                    FileLength = new FileInfo(path).Length,
                };
                _states[sessionId] = state;
            }
            else
            {
                var entries = new List<SessionEntry>();

                // Work on a copy so a failed write leaves the cached state untouched and
                // the next save retries the same delta.
                var next = new PersistedState
                {
                    Exists = true,
                    MessageCount = state.MessageCount,
                    EventCount = state.EventCount,
                    CompactionKey = state.CompactionKey,
                    TodosKey = state.TodosKey,
                    HeaderWritten = state.HeaderWritten,
                    BaseWorkspace = state.BaseWorkspace,
                    CurrentDirectory = state.CurrentDirectory,
                    FileLength = state.FileLength,
                };

                // The header is only re-appended when the recorded directories changed;
                // the loader lets the last header win.
                if ((next.BaseWorkspace != baseWorkspace || next.CurrentDirectory != currentDirectory) &&
                    (baseWorkspace is not null || currentDirectory is not null || next.HeaderWritten))
                {
                    entries.Add(SessionRecord.HeaderEntry(now, baseWorkspace, currentDirectory));
                    next.BaseWorkspace = baseWorkspace;
                    next.CurrentDirectory = currentDirectory;
                    next.HeaderWritten = true;
                }

                for (var i = next.MessageCount; i < history.Count; i++)
                    entries.Add(SessionRecord.MessageEntry(history[i], i, now));

                // Compaction is a snapshot entry: the last one in the file wins, so a new
                // checkpoint (or clearing one) is an append rather than a rewrite.
                if (compactionKey != next.CompactionKey)
                {
                    entries.Add(summary is null
                        ? new SessionEntry(0, null, null, now, Kind: "compaction", ThroughIndex: 0, CompressionCount: 0)
                        : SessionRecord.CompactionEntry(summary, session.CompactionThrough, session.CompressionCount, now));
                    next.CompactionKey = compactionKey;
                }

                // The plan travels with the session; only a changed plan is appended. An
                // emptied plan writes an empty entry so a resume clears it too.
                if (todosKey != next.TodosKey &&
                    (todoEntries.Count > 0 || next.TodosKey is not null))
                    entries.Add(SessionRecord.TodosEntry(todoEntries, now));

                next.TodosKey = todosKey;

                for (var i = next.EventCount; i < transcript.Count; i++)
                    entries.Add(SessionRecord.EventEntry(transcript[i], now));

                appended = entries.Count;
                if (appended > 0)
                    AppendLines(path, entries, flushToDisk: !checkpoint);

                next.MessageCount = history.Count;
                next.EventCount = transcript.Count;
                next.FileLength = new FileInfo(path).Length;
                _states[sessionId] = next;
            }

            if (prune)
                PruneOldSessions(sessionId);

            Log.Debug("session",
                (rewritten
                    ? $"Rewrote '{sessionId}' to '{path}'"
                    : $"Appended {appended} entry(s) to '{sessionId}' at '{path}'") +
                $": {history.Count} message(s)" +
                (summary is null ? string.Empty : ", compaction checkpoint") +
                (todoEntries.Count == 0 ? string.Empty : $", {todoEntries.Count} todo(s)") +
                $", {transcript.Count} transcript event(s)");

            return sessionId;
        }
    }

    private PersistedState LoadState(string sessionId, string path)
    {
        if (!File.Exists(path))
        {
            _states.Remove(sessionId);
            return new PersistedState { Exists = false };
        }

        // A length mismatch means the file changed outside the store (manual edit, another
        // process, a crash mid-append): rescan it instead of trusting stale counts.
        if (_states.TryGetValue(sessionId, out var cached) &&
            new FileInfo(path).Length == cached.FileLength)
            return cached;

        return Scan(path);
    }

    /// <summary>
    /// Derives what a session file already holds using the same rules as the loader, so a
    /// resumed session continues appending exactly where the previous process stopped.
    /// </summary>
    private static PersistedState Scan(string path)
    {
        var state = new PersistedState { Exists = true };

        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (line.Trim().Length == 0)
                    continue;

                SessionEntry? entry;
                try
                {
                    entry = JsonSerializer.Deserialize<SessionEntry>(line, SessionRecord.Options);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (entry is null)
                    continue;

                if (string.Equals(entry.Kind, "session", StringComparison.OrdinalIgnoreCase))
                {
                    state.HeaderWritten = true;
                    state.BaseWorkspace = entry.BaseWorkspace;
                    state.CurrentDirectory = entry.CurrentDirectory;
                }
                else if (string.Equals(entry.Kind, "event", StringComparison.OrdinalIgnoreCase))
                {
                    state.EventCount++;
                }
                else if (string.Equals(entry.Kind, "compaction", StringComparison.OrdinalIgnoreCase))
                {
                    state.CompactionKey = string.IsNullOrWhiteSpace(entry.Summary)
                        ? null
                        : SessionRecord.CompactionKeyOf(entry.Summary, entry.ThroughIndex ?? 0, entry.CompressionCount ?? 1);
                }
                else if (string.Equals(entry.Kind, "todos", StringComparison.OrdinalIgnoreCase))
                {
                    state.TodosKey = SessionRecord.TodosKeyOf(SessionRecord.ToStoredTodos(SessionRecord.RebuildTodos(entry.Todos)));
                }
                else
                {
                    var hasContent = entry.Contents is { Count: > 0 };
                    if (hasContent || !string.IsNullOrEmpty(entry.Text))
                        state.MessageCount++;
                }
            }

            state.FileLength = new FileInfo(path).Length;
            return state;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable file: the next save falls back to a full rewrite.
            return new PersistedState { Exists = false };
        }
    }

    /// <summary>
    /// Writes the whole session to a temporary file and replaces the target in one step.
    /// A crash mid-write leaves the old session intact instead of a half-written file.
    /// </summary>
    private static void WriteFull(
        SessionManager session,
        string path,
        DateTime now,
        string? baseWorkspace,
        string? currentDirectory)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";

        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
        {
            if (baseWorkspace is not null || currentDirectory is not null)
                writer.WriteLine(JsonSerializer.Serialize(SessionRecord.HeaderEntry(now, baseWorkspace, currentDirectory), SessionRecord.Options));

            for (var i = 0; i < session.OriginalHistory.Count; i++)
                writer.WriteLine(JsonSerializer.Serialize(SessionRecord.MessageEntry(session.OriginalHistory[i], i, now), SessionRecord.Options));

            if (session.CompressionSummary is { Length: > 0 } summary)
                writer.WriteLine(JsonSerializer.Serialize(
                    SessionRecord.CompactionEntry(summary, session.CompactionThrough, session.CompressionCount, now), SessionRecord.Options));

            var todos = SessionRecord.ToStoredTodos(session.Todos.Snapshot.Items);
            if (todos.Count > 0)
                writer.WriteLine(JsonSerializer.Serialize(SessionRecord.TodosEntry(todos, now), SessionRecord.Options));

            foreach (var ev in session.Transcript)
                writer.WriteLine(JsonSerializer.Serialize(SessionRecord.EventEntry(ev, now), SessionRecord.Options));

            writer.Flush();
            stream.Flush(flushToDisk: true);
        }

        Replace(temp, path);
    }

    /// <summary>
    /// Appends entries to an existing session file. A torn line from a previous crash is
    /// isolated with a newline first so the new entry does not get glued onto it.
    /// </summary>
    private static void AppendLines(string path, IReadOnlyList<SessionEntry> entries, bool flushToDisk)
    {
        if (entries.Count == 0)
            return;

        var needsNewline = false;
        if (File.Exists(path) && new FileInfo(path).Length > 0)
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            probe.Seek(-1, SeekOrigin.End);
            needsNewline = probe.ReadByte() != '\n';
        }

        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        if (needsNewline)
            writer.Write('\n');

        foreach (var entry in entries)
            writer.WriteLine(JsonSerializer.Serialize(entry, SessionRecord.Options));

        writer.Flush();
        if (flushToDisk)
            stream.Flush(flushToDisk: true);
    }


    /// <summary>
    /// Moves <paramref name="temp"/> over <paramref name="path"/>. Uses
    /// <see cref="File.Replace(string, string, string?)"/> when the target exists so the
    /// session keeps its original creation time, and falls back to a plain move on
    /// filesystems that do not support replace.
    /// </summary>
    private static void Replace(string temp, string path)
    {
        if (!File.Exists(path))
        {
            File.Move(temp, path);
            return;
        }

        try
        {
            File.Replace(temp, path, destinationBackupFileName: null);
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            File.Move(temp, path, overwrite: true);
        }
    }

    /// <summary>Loads a session's messages, or null when the id is unknown or unreadable.</summary>
    public SessionManager? Load(
        string id,
        double compressionThreshold = 0.7,
        int maxContextTokens = 128_000,
        string? modelId = null)
        => LoadWithMetadata(id, compressionThreshold, maxContextTokens, modelId)?.Session;

    /// <summary>
    /// Loads a session together with the working directories recorded in its header.
    /// Returns null when the id is unknown or unreadable.
    /// </summary>
    public LoadedSession? LoadWithMetadata(
        string id,
        double compressionThreshold = 0.7,
        int maxContextTokens = 128_000,
        string? modelId = null)
    {
        var path = Path.Combine(_directory, id + ".jsonl");
        if (!File.Exists(path))
            return null;

        try
        {
            var messages = new List<ChatMessage>();
            var events = new List<TranscriptEvent>();
            var todos = new List<TodoItem>();
            string? summary = null;
            string? baseWorkspace = null;
            string? currentDirectory = null;
            var compactionThrough = 0;
            var compressionCount = 0;
            var unreadable = 0;

            foreach (var line in File.ReadLines(path))
            {
                if (line.Trim().Length == 0)
                    continue;

                // A single damaged line (truncated write, manual edit) must not cost the
                // rest of the conversation: skip it and keep going.
                SessionEntry? entry;
                try
                {
                    entry = JsonSerializer.Deserialize<SessionEntry>(line, SessionRecord.Options);
                }
                catch (JsonException ex)
                {
                    // A single damaged line (truncated write, manual edit) must not cost the
                    // rest of the conversation: skip it and keep going.
                    unreadable++;
                    Log.Warning("session",
                        $"Skipped an unreadable line in '{path}' (line {unreadable}): {ex.Message}");
                    continue;
                }

                if (entry is null)
                    continue;

                if (string.Equals(entry.Kind, "session", StringComparison.OrdinalIgnoreCase))
                {
                    // Header: directories the session was saved with. Not a message.
                    baseWorkspace = entry.BaseWorkspace;
                    currentDirectory = entry.CurrentDirectory;
                }
                else if (string.Equals(entry.Kind, "event", StringComparison.OrdinalIgnoreCase))
                {
                    events.Add(SessionRecord.RebuildEvent(entry));
                }
                else if (string.Equals(entry.Kind, "compaction", StringComparison.OrdinalIgnoreCase))
                {
                    summary = entry.Summary;
                    compactionThrough = entry.ThroughIndex ?? 0;
                    compressionCount = entry.CompressionCount ?? 1;
                }
                else if (string.Equals(entry.Kind, "todos", StringComparison.OrdinalIgnoreCase))
                {
                    todos = SessionRecord.RebuildTodos(entry.Todos);
                }
                else
                {
                    // Skip entries that carry nothing (for example an assistant turn whose
                    // only content was reasoning, which is not persisted): sending an empty
                    // message back to the provider can be rejected.
                    var hasContent = entry.Contents is { Count: > 0 };
                    if (hasContent || !string.IsNullOrEmpty(entry.Text))
                        messages.Add(SessionRecord.Rebuild(entry));
                }
            }

            // Nothing survived and the file was not merely empty: treat it as unreadable so
            // resuming fails loudly instead of opening a silently empty conversation.
            if (messages.Count == 0 && events.Count == 0 && summary is null && unreadable > 0)
            {
                Log.Warning("session",
                    $"Session '{id}' at '{path}' yielded nothing usable ({unreadable} unreadable line(s))");
                return null;
            }

            var session = new SessionManager(compressionThreshold, maxContextTokens, modelId: modelId);
            session.Restore(messages, summary, compactionThrough, compressionCount);
            session.ReplaceTranscript(events);
            if (todos.Count > 0)
                session.Todos.Replace(todos);

            Log.Debug("session",
                $"Loaded '{id}' from '{path}': {messages.Count} message(s), {events.Count} event(s)" +
                (summary is null ? string.Empty : ", compaction checkpoint") +
                (todos.Count == 0 ? string.Empty : $", {todos.Count} todo(s)") +
                (currentDirectory is null ? string.Empty : $", cwd '{currentDirectory}'"));

            return new LoadedSession(session, baseWorkspace, currentDirectory);
        }
        catch (IOException ex)
        {
            Log.Error("session", $"Could not read the session file '{path}'", ex);
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Error("session", $"No permission to read the session file '{path}'", ex);
            return null;
        }
        catch (JsonException ex)
        {
            Log.Error("session", $"Could not parse the session file '{path}'", ex);
            return null;
        }
    }

    /// <summary>All stored sessions, newest first.</summary>
    public IReadOnlyList<SessionInfo> List()
    {
        var result = new List<SessionInfo>();

        try
        {
            if (!System.IO.Directory.Exists(_directory))
                return result;

            foreach (var file in System.IO.Directory.EnumerateFiles(_directory, "*.jsonl"))
            {
                var info = Describe(file);
                if (info is not null)
                    result.Add(info);
            }
        }
        catch (IOException)
        {
            return result;
        }
        catch (UnauthorizedAccessException)
        {
            return result;
        }

        // Newest first. Ids are timestamp-prefixed for generated sessions, so an id
        // tiebreaker keeps the order stable when two files share a filesystem timestamp
        // (common on coarse-grained filesystems and in fast tests).
        result.Sort((a, b) =>
        {
            var byUpdated = b.UpdatedUtc.CompareTo(a.UpdatedUtc);
            return byUpdated != 0 ? byUpdated : string.CompareOrdinal(b.Id, a.Id);
        });
        return result;
    }

    /// <summary>Most recently updated session, or null when none exists.</summary>
    public SessionInfo? Latest()
    {
        var sessions = List();
        return sessions.Count == 0 ? null : sessions[0];
    }

    /// <summary>Deletes a stored session.</summary>
    public bool Delete(string id)
    {
        lock (_gate)
        {
            try
            {
                var path = Path.Combine(_directory, id + ".jsonl");
                if (!File.Exists(path))
                    return false;

                File.Delete(path);
                _states.Remove(id);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    private SessionInfo? Describe(string file)
    {
        try
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var created = File.GetCreationTimeUtc(file);
            var updated = File.GetLastWriteTimeUtc(file);

            var count = 0;
            string? title = null;
            string? eventTitle = null;
            var compacted = false;
            string? baseWorkspace = null;
            string? currentDirectory = null;

            foreach (var line in File.ReadLines(file))
            {
                if (line.Trim().Length == 0)
                    continue;

                // A single damaged line (truncated write, manual edit) must not cost the
                // rest of the conversation: skip it and keep going.
                SessionEntry? entry;
                try
                {
                    entry = JsonSerializer.Deserialize<SessionEntry>(line, SessionRecord.Options);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (entry is null)
                    continue;

                if (string.Equals(entry.Kind, "session", StringComparison.OrdinalIgnoreCase))
                {
                    baseWorkspace = entry.BaseWorkspace;
                    currentDirectory = entry.CurrentDirectory;
                    continue;
                }

                if (string.Equals(entry.Kind, "event", StringComparison.OrdinalIgnoreCase))
                {
                    // A session checkpointed mid-first-turn has no stored messages yet; its
                    // title still has to identify the prompt in /resume, so fall back to
                    // the first user transcript event.
                    if (eventTitle is null &&
                        string.Equals(entry.Type, "user", StringComparison.OrdinalIgnoreCase))
                        eventTitle = TruncateTitle(entry.Text ?? string.Empty);

                    continue;
                }

                if (string.Equals(entry.Kind, "compaction", StringComparison.OrdinalIgnoreCase))
                {
                    compacted = !string.IsNullOrWhiteSpace(entry.Summary);
                    continue;
                }

                // The plan is not a message; counting it would inflate the message total.
                if (string.Equals(entry.Kind, "todos", StringComparison.OrdinalIgnoreCase))
                    continue;

                count++;

                if (title is null && string.Equals(entry.Role, ChatRole.User.Value, StringComparison.Ordinal))
                    title = TruncateTitle(entry.Text ?? string.Empty);
            }

            return new SessionInfo(
                name, file, created, updated, count, title ?? eventTitle ?? "(empty)", compacted,
                baseWorkspace, currentDirectory);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Deletes the oldest sessions beyond the retention limit. The session that was just
    /// written is never pruned, even when it is old (for example an old session the user
    /// resumed and then saved again).
    /// </summary>
    private void PruneOldSessions(string? keepId = null)
    {
        try
        {
            var sessions = List();
            if (sessions.Count <= MaxSessions)
                return;

            var others = sessions.Where(s => !string.Equals(s.Id, keepId, StringComparison.Ordinal));
            var keep = others
                .Take(MaxSessions - (keepId is null ? 0 : 1))
                .Select(s => s.Id)
                .ToHashSet(StringComparer.Ordinal);

            if (keepId is not null)
                keep.Add(keepId);

            foreach (var session in sessions)
            {
                if (!keep.Contains(session.Id))
                    Delete(session.Id);
            }
        }
        catch (IOException)
        {
            // Pruning is best effort.
        }
    }


    private static string TruncateTitle(string value)
    {
        var firstLine = value.Split('\n')[0].Trim();
        return firstLine.Length <= MaxTitleLength
            ? firstLine
            : firstLine[..MaxTitleLength] + "...";
    }

    /// <summary>
    /// Generates a session id: <c>yyyyMMdd-HHmmss-XXXX</c>, so ids sort by creation time and
    /// two sessions started in the same second still differ. Public because a session id is
    /// chosen when the session <em>starts</em> (the log file is named after it), not when it
    /// is first saved.
    /// </summary>
    public static string NewSessionId()
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var suffix = Guid.NewGuid().ToString("N")[..4];
        return $"{stamp}-{suffix}";
    }

}
