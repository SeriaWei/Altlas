using System.Text.Json;
using Microsoft.Extensions.AI;
using Altlas.Core.Logging;

namespace Altlas.Core;

/// <summary>
/// What has already been appended to a session's file, so a save only writes the delta
/// instead of rewriting the whole conversation. Rebuilt by scanning the file the first time
/// this process sees it, or when the file changed outside the store.
/// </summary>
internal sealed class SessionScan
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

/// <summary>Everything a session file restores: history, display transcript, plan, checkpoint and directories.</summary>
internal sealed record SessionContent(
    IReadOnlyList<ChatMessage> Messages,
    IReadOnlyList<TranscriptEvent> Events,
    IReadOnlyList<TodoItem> Todos,
    string? Summary,
    int CompactionThrough,
    int CompressionCount,
    string? BaseWorkspace,
    string? CurrentDirectory);

/// <summary>
/// Reads session JSONL files: derives what a file already holds (for incremental saves),
/// replays it into a conversation, and summarizes it for the sidebar. File writing and the
/// directory layout stay in <see cref="SessionStore"/>.
/// </summary>
internal static class SessionReader
{
    private const int MaxTitleLength = 60;

    /// <summary>
    /// Derives what a session file already holds using the same rules as the loader, so a
    /// resumed session continues appending exactly where the previous process stopped.
    /// </summary>
    public static SessionScan Scan(string path)
    {
        var state = new SessionScan { Exists = true };

        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (line.Trim().Length == 0)
                    continue;

                var entry = TryParse(line);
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
                    state.TodosKey = SessionRecord.TodosKeyOf(
                        SessionRecord.ToStoredTodos(SessionRecord.RebuildTodos(entry.Todos)));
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
            return new SessionScan { Exists = false };
        }
    }

    /// <summary>
    /// Replays a session file. Returns null when the file cannot be read, or when nothing
    /// usable survived and the file was not merely empty.
    /// </summary>
    public static SessionContent? Read(string id, string path)
    {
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

            return new SessionContent(
                messages, events, todos, summary, compactionThrough, compressionCount,
                baseWorkspace, currentDirectory);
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

    /// <summary>Reads a session's metadata for the sidebar, or null when the file is unreadable.</summary>
    public static SessionInfo? Describe(string file)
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

                var entry = TryParse(line);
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

    private static SessionEntry? TryParse(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<SessionEntry>(line, SessionRecord.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string TruncateTitle(string value)
    {
        var firstLine = value.Split('\n')[0].Trim();
        return firstLine.Length <= MaxTitleLength
            ? firstLine
            : firstLine[..MaxTitleLength] + "...";
    }
}
