using Altlas.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Altlas.Tests;

[Collection(ProcessGlobalCollection.Name)]
public class SessionStoreTests : IDisposable
{
    private readonly TempDirectory _directory;

    public SessionStoreTests()
    {
        _directory = TempDirectory.Create();
    }

    [Fact]
    public void Save_Then_Load_RestoresMessages()
    {
        var store = new SessionStore(_directory.Path);
        var session = new SessionManager();
        session.AddUserMessage("hello");
        session.AddAssistantMessage("hi there");

        var id = store.Save(session);

        Assert.False(string.IsNullOrEmpty(id));

        var loaded = store.Load(id);
        Assert.NotNull(loaded);
        Assert.Equal(2, loaded!.OriginalHistory.Count);
        Assert.Equal("hello", loaded.OriginalHistory[0].Text);
        Assert.Equal(ChatRole.User, loaded.OriginalHistory[0].Role);
        Assert.Equal("hi there", loaded.OriginalHistory[1].Text);
    }

    [Fact]
    public void Save_WithExplicitId_Overwrites()
    {
        var store = new SessionStore(_directory.Path);
        var session = new SessionManager();
        session.AddUserMessage("first");

        store.Save(session, "fixed-id");
        session.AddUserMessage("second");
        store.Save(session, "fixed-id");

        Assert.Single(store.List());

        var loaded = store.Load("fixed-id");
        Assert.Equal(2, loaded!.OriginalHistory.Count);
    }

    [Fact]
    public void List_ReturnsNewestFirst_WithTitles()
    {
        var store = new SessionStore(_directory.Path);

        var first = new SessionManager();
        first.AddUserMessage("investigate the failing test");
        first.AddAssistantMessage("ok");
        store.Save(first, "20250101-000000-aaaa");

        var second = new SessionManager();
        second.AddUserMessage("refactor the parser");
        store.Save(second, "20250102-000000-bbbb");

        var sessions = store.List();

        Assert.Equal(2, sessions.Count);
        Assert.Equal("20250102-000000-bbbb", sessions[0].Id);
        Assert.Contains("investigate", sessions[1].Title);
        Assert.True(sessions[0].MessageCount >= 1);
    }

    [Fact]
    public void Latest_ReturnsNull_WhenNothingSaved()
    {
        var store = new SessionStore(_directory.Path);

        Assert.Null(store.Latest());
        Assert.Empty(store.List());
    }

    [Fact]
    public void DefaultDirectory_EncodesWorkspaceIntoSubdirectory()
    {
        var store = new SessionStore(workspaceDirectory: @"D:\Projects\Altlas");

        Assert.Equal("D--Projects-Altlas", Path.GetFileName(store.DirectoryPath));
    }

    [Fact]
    public void DefaultDirectory_WithoutWorkspace_UsesPlainRoot()
    {
        var store = new SessionStore();

        Assert.Equal("sessions", Path.GetFileName(store.DirectoryPath));
    }

    [Fact]
    public void Save_UnderEncodedWorkspaceDirectory()
    {
        // Real directories under the throwaway home, so saving stays inside the test process
        // while the test still covers the default (workspace-partitioned) layout end to end.
        var workspace = Path.Combine(TestEnvironment.ThrowawayHome, "Projects", "Altlas");
        var store = new SessionStore(workspaceDirectory: workspace);

        var session = new SessionManager();
        session.AddUserMessage("hello");

        var id = store.Save(session);

        Assert.True(File.Exists(Path.Combine(store.DirectoryPath, id + ".jsonl")));
    }

    [Fact]
    public void Workspaces_ArePartitioned()
    {
        var first = new SessionStore(workspaceDirectory: Path.Combine(TestEnvironment.ThrowawayHome, "Projects", "A"));
        var second = new SessionStore(workspaceDirectory: Path.Combine(TestEnvironment.ThrowawayHome, "Projects", "B"));

        Assert.NotEqual(first.DirectoryPath, second.DirectoryPath);

        var session = new SessionManager();
        session.AddUserMessage("in A");
        first.Save(session, "aaa");

        Assert.Empty(second.List());
        Assert.Null(second.Load("aaa"));
    }

    [Fact]
    public void Load_UnknownId_ReturnsNull()
    {
        var store = new SessionStore(_directory.Path);

        Assert.Null(store.Load("does-not-exist"));
    }

    [Fact]
    public void Delete_RemovesTheSession()
    {
        var store = new SessionStore(_directory.Path);
        var session = new SessionManager();
        session.AddUserMessage("x");
        store.Save(session, "to-delete");

        Assert.True(store.Delete("to-delete"));
        Assert.Empty(store.List());
        Assert.False(store.Delete("to-delete"));
    }

    [Fact]
    public void CorruptedFile_IsIgnoredNotThrown()
    {
        var store = new SessionStore(_directory.Path);
        var path = System.IO.Path.Combine(_directory.Path, "broken.jsonl");
        System.IO.Directory.CreateDirectory(_directory.Path);
        File.WriteAllText(path, "this is not json\n{{{");

        Assert.Null(store.Load("broken"));
    }

    [Fact]
    public void Load_SkipsDamagedLinesAndKeepsTheRest()
    {
        var store = new SessionStore(_directory.Path);
        var session = new SessionManager();
        session.AddUserMessage("hello");
        session.AddAssistantMessage("hi there");

        var id = store.Save(session, "partly-broken");
        var path = System.IO.Path.Combine(_directory.Path, id + ".jsonl");

        // A truncated line in the middle (crash, manual edit) must not cost the file.
        var lines = File.ReadAllLines(path).ToList();
        lines.Insert(1, "{ this line is broken");
        File.WriteAllLines(path, lines);

        var loaded = store.Load(id);

        Assert.NotNull(loaded);
        Assert.Equal(2, loaded!.OriginalHistory.Count);
        Assert.Equal("hello", loaded.OriginalHistory[0].Text);
        Assert.Equal("hi there", loaded.OriginalHistory[1].Text);
    }

    [Fact]
    public void Save_LeavesNoTemporaryFileBehind()
    {
        var store = new SessionStore(_directory.Path);
        var session = new SessionManager();
        session.AddUserMessage("hello");

        store.Save(session, "atomic");

        Assert.Empty(System.IO.Directory.EnumerateFiles(_directory.Path, "*.tmp"));
    }

    [Fact]
    public async Task Save_Then_Load_RestoresTheCompactionCheckpoint()
    {
        var store = new SessionStore(_directory.Path);
        var session = new SessionManager(compressionThreshold: 0.01, maxContextTokens: 400);

        for (var i = 0; i < 8; i++)
        {
            session.AddUserMessage($"Question {i} " + new string('q', 120));
            session.AddAssistantMessage($"Answer {i} " + new string('a', 120));
        }

        await session.CompressAsync(new FixedChatClient("A compact summary of the earlier questions."));
        Assert.True(session.IsCompressed);

        var id = store.Save(session, "compacted");
        var loaded = store.Load(id);

        Assert.NotNull(loaded);
        Assert.True(loaded!.IsCompressed);
        Assert.Equal(session.CompressionSummary, loaded.CompressionSummary);
        Assert.Equal(session.CompactionThrough, loaded.CompactionThrough);
        Assert.Equal(session.CompressionCount, loaded.CompressionCount);
        Assert.Equal(session.CompressedHistory.Count, loaded.CompressedHistory.Count);
        Assert.Equal(session.EstimatedTokens, loaded.EstimatedTokens);

        var info = Assert.Single(store.List());
        Assert.True(info.IsCompacted);
    }

    [Fact]
    public void Save_Then_LoadWithMetadata_RestoresDirectories()
    {
        var store = new SessionStore(_directory.Path);
        var session = new SessionManager();
        session.AddUserMessage("hello");

        store.Save(session, "with-cwd", _directory.Path, _directory.Path);

        var loaded = store.LoadWithMetadata("with-cwd");

        Assert.NotNull(loaded);
        Assert.Equal(_directory.Path, loaded!.BaseWorkspace);
        Assert.Equal(_directory.Path, loaded.CurrentDirectory);
        Assert.Single(loaded.Session.OriginalHistory);
    }

    [Fact]
    public void List_ExposesRecordedDirectories()
    {
        var store = new SessionStore(_directory.Path);
        var session = new SessionManager();
        session.AddUserMessage("hello");

        store.Save(session, "listed", _directory.Path, _directory.Path);

        var info = Assert.Single(store.List());
        Assert.Equal(_directory.Path, info.BaseWorkspace);
        Assert.Equal(_directory.Path, info.CurrentDirectory);
        Assert.Equal(1, info.MessageCount);
    }

    [Fact]
    public void ResumeDirectory_FallsBackToBase_WhenCurrentDirectoryIsGone()
    {
        var store = new SessionStore(_directory.Path);
        var session = new SessionManager();
        session.AddUserMessage("hello");

        var missing = Path.Combine(_directory.Path, "removed-worktree");
        store.Save(session, "gone", _directory.Path, missing);

        var info = Assert.Single(store.List());
        Assert.Equal(missing, info.CurrentDirectory);
        Assert.Equal(_directory.Path, info.ResumeDirectory);
    }

    [Fact]
    public void Load_LegacyFileWithoutHeader_HasNoDirectories()
    {
        var store = new SessionStore(_directory.Path);
        var session = new SessionManager();
        session.AddUserMessage("legacy");

        store.Save(session, "legacy");

        var loaded = store.LoadWithMetadata("legacy");
        Assert.NotNull(loaded);
        Assert.Null(loaded!.BaseWorkspace);
        Assert.Null(loaded.CurrentDirectory);
    }

    [Fact]
    public void Save_AppendsOnlyNewEntries()
    {
        var store = new SessionStore(_directory.Path);
        var session = new SessionManager();
        session.AddUserMessage("first");

        var id = store.Save(session, "growing");
        var path = System.IO.Path.Combine(_directory.Path, id + ".jsonl");
        var before = File.ReadAllLines(path);

        session.AddAssistantMessage("second");
        store.Save(session, "growing");

        var after = File.ReadAllLines(path);
        Assert.Equal(before, after.Take(before.Length).ToArray());
        Assert.True(after.Length > before.Length);

        var loaded = store.Load(id);
        Assert.Equal(2, loaded!.OriginalHistory.Count);
        Assert.Equal("second", loaded.OriginalHistory[1].Text);
    }

    [Fact]
    public void Save_AfterTruncatedLastLine_IsolatesItAndKeepsNewData()
    {
        var store = new SessionStore(_directory.Path);
        var session = new SessionManager();
        session.AddUserMessage("first");
        var id = store.Save(session, "torn");
        var path = System.IO.Path.Combine(_directory.Path, id + ".jsonl");

        // Simulate a crash mid-append: a partial JSON line with no trailing newline.
        File.AppendAllText(path, "{\"Role\":\"assistant\",\"Te");

        session.AddAssistantMessage("second");
        store.Save(session, "torn");

        var loaded = store.Load(id);
        Assert.NotNull(loaded);
        Assert.Equal(2, loaded!.OriginalHistory.Count);
        Assert.Equal("second", loaded.OriginalHistory[1].Text);
    }

    [Fact]
    public void Save_FromANewStoreInstance_ContinuesWithoutDuplicates()
    {
        var first = new SessionStore(_directory.Path);
        var session = new SessionManager();
        session.AddUserMessage("one");
        session.AddAssistantMessage("two");
        var id = first.Save(session, "resumed");

        // New process: a fresh store and the session loaded back from disk.
        var second = new SessionStore(_directory.Path);
        var loaded = second.Load(id)!;
        loaded.AppendHistory([new ChatMessage(ChatRole.User, "three")]);
        second.Save(loaded, id);

        var reloaded = second.Load(id)!;
        Assert.Equal(3, reloaded.OriginalHistory.Count);
        Assert.Equal("three", reloaded.OriginalHistory[2].Text);
    }

    [Fact]
    public async Task Save_AppendsPlanAndCompactionUpdates_LastEntryWins()
    {
        var store = new SessionStore(_directory.Path);
        var session = new SessionManager(compressionThreshold: 0.01, maxContextTokens: 400);

        for (var i = 0; i < 8; i++)
        {
            session.AddUserMessage($"Question {i} " + new string('q', 120));
            session.AddAssistantMessage($"Answer {i} " + new string('a', 120));
        }

        store.Save(session, "updated");

        session.Todos.Add([new TodoInput("Plan A")]);
        store.Save(session, "updated");

        session.Todos.Clear();
        store.Save(session, "updated");

        await session.CompressAsync(new FixedChatClient("A compact summary of the earlier questions."));
        store.Save(session, "updated");

        var loaded = store.Load("updated")!;
        Assert.True(loaded.IsCompressed);
        Assert.Equal(session.CompactionThrough, loaded.CompactionThrough);
        Assert.True(loaded.Todos.Snapshot.IsEmpty);
        Assert.Equal(session.OriginalHistory.Count, loaded.OriginalHistory.Count);
    }

    private sealed class FixedChatClient(string response) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken ct = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, response)));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken ct = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    public void Dispose() => _directory.Dispose();
}

public class FileSnapshotTests
{
    [Fact]
    public void Capture_Then_Undo_RestoresPreviousContent()
    {
        using var directory = TempDirectory.Create();
        var path = System.IO.Path.Combine(directory.Path, "a.txt");
        File.WriteAllText(path, "before");

        var store = new FileSnapshotStore();
        store.BeginTurn();
        store.Capture(path);
        File.WriteAllText(path, "after");

        Assert.True(store.CanUndo);
        Assert.Equal(new[] { path }, store.UndoLastTurn());
        Assert.Equal("before", File.ReadAllText(path));
        Assert.False(store.CanUndo);
    }

    [Fact]
    public void Capture_MissingFile_UndoDeletesIt()
    {
        using var directory = TempDirectory.Create();
        var path = System.IO.Path.Combine(directory.Path, "new.txt");

        var store = new FileSnapshotStore();
        store.BeginTurn();
        store.Capture(path);
        File.WriteAllText(path, "created by the agent");

        store.UndoLastTurn();

        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Capture_IsIdempotentPerTurn()
    {
        using var directory = TempDirectory.Create();
        var path = System.IO.Path.Combine(directory.Path, "a.txt");
        File.WriteAllText(path, "v1");

        var store = new FileSnapshotStore();
        store.BeginTurn();
        store.Capture(path);
        store.Capture(path);

        Assert.Single(store.UndoableFiles);
    }

    [Fact]
    public void Undo_WalksBackThroughTurns()
    {
        using var directory = TempDirectory.Create();
        var path = System.IO.Path.Combine(directory.Path, "a.txt");
        File.WriteAllText(path, "v1");

        var store = new FileSnapshotStore();

        store.BeginTurn();
        store.Capture(path);
        File.WriteAllText(path, "v2");

        store.BeginTurn();
        store.Capture(path);
        File.WriteAllText(path, "v3");

        store.UndoLastTurn();
        Assert.Equal("v2", File.ReadAllText(path));

        store.UndoLastTurn();
        Assert.Equal("v1", File.ReadAllText(path));

        Assert.False(store.CanUndo);
        Assert.Empty(store.UndoLastTurn());
    }

    [Fact]
    public void Capture_SkipsOversizedFiles()
    {
        using var directory = TempDirectory.Create();
        var path = System.IO.Path.Combine(directory.Path, "big.bin");
        File.WriteAllBytes(path, new byte[5 * 1024 * 1024]);

        var store = new FileSnapshotStore();
        store.BeginTurn();
        store.Capture(path);

        Assert.Empty(store.UndoableFiles);
    }

    [Fact]
    public void Capture_Directory_IsIgnored()
    {
        using var directory = TempDirectory.Create();

        var store = new FileSnapshotStore();
        store.BeginTurn();
        store.Capture(directory.Path);

        Assert.Empty(store.UndoableFiles);
        Assert.True(Directory.Exists(directory.Path));
    }

    [Fact]
    public void Clear_DropsEverything()
    {
        using var directory = TempDirectory.Create();
        var path = System.IO.Path.Combine(directory.Path, "a.txt");
        File.WriteAllText(path, "x");

        var store = new FileSnapshotStore();
        store.BeginTurn();
        store.Capture(path);
        store.Clear();

        Assert.False(store.CanUndo);
    }
}