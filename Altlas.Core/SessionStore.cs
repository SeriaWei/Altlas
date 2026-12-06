using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>Metadata about a persisted session.</summary>
/// <param name="Id">Session identifier (also the file name without extension).</param>
/// <param name="FilePath">Absolute path of the JSONL file.</param>
/// <param name="CreatedUtc">When the session was first saved.</param>
/// <param name="UpdatedUtc">When it was last saved.</param>
/// <param name="MessageCount">Number of stored messages.</param>
/// <param name="Title">First user message, truncated.</param>
public sealed record SessionInfo(
    string Id,
    string FilePath,
    DateTime CreatedUtc,
    DateTime UpdatedUtc,
    int MessageCount,
    string Title);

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

    /// <param name="directory">Explicit session directory (tests); overrides the default.</param>
    /// <param name="workspaceDirectory">Workspace whose sessions are stored; encoded into the default directory.</param>
    public SessionStore(string? directory = null, string? workspaceDirectory = null)
    {
        _directory = directory ?? DefaultDirectory(workspaceDirectory);
    }

    /// <summary>Absolute path of the session directory.</summary>
    public string DirectoryPath => _directory;

    public static string DefaultDirectory(string? workspaceDirectory = null)
    {
        var home = Environment.GetEnvironmentVariable("ALTLAS_HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var root = Path.Combine(home, ".altlas", "sessions");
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

    /// <summary>
    /// Writes the session to disk and returns its id.
    /// </summary>
    /// <param name="session">Session to persist.</param>
    /// <param name="id">Existing id to overwrite, or null to create a new one.</param>
    /// <returns>The session id.</returns>
    public string Save(SessionManager session, string? id = null)
    {
        var sessionId = string.IsNullOrWhiteSpace(id) ? NewId() : id!;
        var now = DateTime.UtcNow;

        System.IO.Directory.CreateDirectory(_directory);

        var path = Path.Combine(_directory, sessionId + ".jsonl");
        var created = File.Exists(path) ? File.GetCreationTimeUtc(path) : now;

        var entries = session.OriginalHistory
            .Select((message, index) => new SessionEntry(
                index,
                message.Role.Value,
                SessionManager.Describe(message),
                now))
            .ToList();

        using var writer = new StreamWriter(path, append: false, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        foreach (var entry in entries)
            writer.WriteLine(JsonSerializer.Serialize(entry, JsonOptions));

        PruneOldSessions();

        return sessionId;
    }

    /// <summary>Loads a session's messages, or null when the id is unknown or unreadable.</summary>
    public SessionManager? Load(string id, double compressionThreshold = 0.7, int maxContextTokens = 128_000)
    {
        var path = Path.Combine(_directory, id + ".jsonl");
        if (!File.Exists(path))
            return null;

        try
        {
            var messages = new List<ChatMessage>();

            foreach (var line in File.ReadLines(path))
            {
                if (line.Trim().Length == 0)
                    continue;

                var entry = JsonSerializer.Deserialize<SessionEntry>(line, JsonOptions);
                if (entry is null)
                    continue;

                messages.Add(Rebuild(entry));
            }

            var session = new SessionManager(compressionThreshold, maxContextTokens);
            session.ReplaceHistory(messages);
            return session;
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

        result.Sort((a, b) => b.UpdatedUtc.CompareTo(a.UpdatedUtc));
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
        try
        {
            var path = Path.Combine(_directory, id + ".jsonl");
            if (!File.Exists(path))
                return false;

            File.Delete(path);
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

    private SessionInfo? Describe(string file)
    {
        try
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var created = File.GetCreationTimeUtc(file);
            var updated = File.GetLastWriteTimeUtc(file);

            var count = 0;
            string? title = null;

            foreach (var line in File.ReadLines(file))
            {
                if (line.Trim().Length == 0)
                    continue;

                count++;

                var entry = JsonSerializer.Deserialize<SessionEntry>(line, JsonOptions);
                if (entry is null)
                    continue;

                if (title is null && string.Equals(entry.Role, ChatRole.User.Value, StringComparison.Ordinal))
                    title = TruncateTitle(entry.Text);
            }

            return new SessionInfo(name, file, created, updated, count, title ?? "(empty)");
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

    private void PruneOldSessions()
    {
        try
        {
            var sessions = List();
            if (sessions.Count <= MaxSessions)
                return;

            foreach (var session in sessions.Skip(MaxSessions))
                Delete(session.Id);
        }
        catch (IOException)
        {
            // Pruning is best effort.
        }
    }

    private static ChatMessage Rebuild(SessionEntry entry)
    {
        var role = entry.Role switch
        {
            "user" => ChatRole.User,
            "assistant" => ChatRole.Assistant,
            "tool" => ChatRole.Tool,
            "system" => ChatRole.System,
            _ => ChatRole.User,
        };

        // Rich tool-call content is flattened back to text: resuming a session does not
        // need byte-exact reconstruction, only the information the model needs.
        return new ChatMessage(role, entry.Text);
    }

    private static string TruncateTitle(string value)
    {
        var firstLine = value.Split('\n')[0].Trim();
        return firstLine.Length <= MaxTitleLength
            ? firstLine
            : firstLine[..MaxTitleLength] + "...";
    }

    private static string NewId()
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var suffix = Guid.NewGuid().ToString("N")[..4];
        return $"{stamp}-{suffix}";
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    private sealed record SessionEntry(
        int Index,
        string Role,
        string Text,
        DateTime Timestamp);
}