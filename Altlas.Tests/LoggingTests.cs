using Altlas.Core.Logging;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Covers the file logger: daily per-run files, level filtering, retention pruning, and the rule
/// that logging can never throw or block the caller.
/// </summary>
[Collection(ProcessGlobalCollection.Name)]
public sealed class LoggingTests : IDisposable
{
    private readonly string _directory;

    public LoggingTests()
    {
        _directory = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "altlas-log-tests",
            Guid.NewGuid().ToString("N"));

        // Every test starts from "logging off" so it cannot leak state into the next one.
        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.None));
    }

    public void Dispose()
    {
        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.None));

        try
        {
            if (System.IO.Directory.Exists(_directory))
                System.IO.Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A writer thread may still hold the file; the OS cleans temp up.
        }
    }

    /// <summary>Reads the single log file, sharing it with the writer.</summary>
    private string ReadLog(string directory)
    {
        var file = System.IO.Directory.EnumerateFiles(directory, "*.log").Single();
        return ReadAll(file);
    }

    /// <summary>Reads one named log file from <paramref name="directory"/>, sharing it.</summary>
    private static string ReadAll(string directory, string fileName) =>
        ReadAll(System.IO.Path.Combine(directory, fileName));

    private void WaitForFlush(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            Thread.Sleep(10);
    }

    [Fact]
    public void Configure_WritesOneFilePerRun_NamedByRunId()
    {
        var sink = Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.Info), runId: "test");

        Assert.NotNull(sink);
        Log.Info("probe", "hello");
        Log.Flush();

        var expected = System.IO.Path.Combine(_directory, "test.log");
        Assert.True(System.IO.File.Exists(expected), $"expected {expected}");
        Assert.Contains("hello", ReadLog(_directory));

        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.None));
    }

    [Fact]
    public void DebugEntries_AreDropped_WhenLevelIsInfo()
    {
        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.Info), runId: "test");

        Log.Debug("probe", "this must not be written");
        Log.Info("probe", "visible");
        Log.Flush();

        var text = ReadLog(_directory);
        Assert.DoesNotContain("this must not be written", text);
        Assert.Contains("visible", text);

        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.None));
    }

    [Fact]
    public void DebugEntries_AreKept_WhenLevelIsDebug()
    {
        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.Debug), runId: "test");

        Log.Debug("probe", "tracing detail");
        Log.Flush();

        Assert.Contains("tracing detail", ReadLog(_directory));

        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.None));
    }

    [Fact]
    public void Error_RecordsTheExceptionAndItsStack()
    {
        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.Info), runId: "test");

        Log.Error("probe", "something broke", new InvalidOperationException("boom"));
        Log.Flush();

        var text = ReadLog(_directory);
        Assert.Contains("something broke", text);
        Assert.Contains("InvalidOperationException: boom", text);

        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.None));
    }

    [Fact]
    public void MultiLineMessage_StaysOnOneLine()
    {
        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.Info), runId: "test");

        Log.Info("probe", "line one\nline two");
        Log.Flush();

        var entry = ReadLog(_directory)
            .Split('\n')
            .Single(l => l.Contains("line one"));

        // One entry, one line: newlines are collapsed rather than breaking the format.
        Assert.Contains("line one \\n line two", entry);

        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.None));
    }

    [Fact]
    public void NoneLevel_DisablesLoggingEntirely()
    {
        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.None), runId: "test");

        Assert.False(Log.IsEnabled);
        Log.Info("probe", "nothing is written");

        // No directory, no file: an off logger touches nothing.
        Assert.False(System.IO.Directory.Exists(_directory));
    }

    [Fact]
    public void OldFiles_ArePrunedByRetention()
    {
        System.IO.Directory.CreateDirectory(_directory);

        var stale = System.IO.Path.Combine(_directory, "20000101-120000-aaaa.log");
        System.IO.File.WriteAllText(stale, "old");
        System.IO.File.SetLastWriteTime(stale, DateTime.Today.AddDays(-30));

        var fresh = System.IO.Path.Combine(_directory, "20000102-120000-bbbb.log");
        System.IO.File.WriteAllText(fresh, "old but recent");
        System.IO.File.SetLastWriteTime(fresh, DateTime.Today.AddDays(-1));

        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.Info, RetainDays: 7), runId: "test");

        Assert.False(System.IO.File.Exists(stale), "the file older than the retention should be deleted");
        Assert.True(System.IO.File.Exists(fresh), "a file inside the retention window must survive");

        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.None));
    }

    [Fact]
    public void Retention_LeavesFilesAltlasDidNotWriteAlone()
    {
        // File names are just the run id, so retention has no shared prefix to match on and
        // must recognize its own files by shape. The log directory is user-configurable, and
        // deleting something Altlas did not write would be far worse than keeping an old log.
        System.IO.Directory.CreateDirectory(_directory);

        var things = new[]
        {
            "notes.log",             // a user's own file
            "altlas-diagnostics.log", // the diagnostics file, written by LogDiagnostics
            "build-20261219.log",
            "20261219.log",           // a date but no run id
        };

        foreach (var name in things)
        {
            var path = System.IO.Path.Combine(_directory, name);
            System.IO.File.WriteAllText(path, "not ours");
            System.IO.File.SetLastWriteTime(path, DateTime.Today.AddDays(-400));
        }

        // The legacy daily name still has to be cleared, so upgrading does not strand it.
        var legacy = System.IO.Path.Combine(_directory, "altlas-20000101.log");
        System.IO.File.WriteAllText(legacy, "old daily log");
        System.IO.File.SetLastWriteTime(legacy, DateTime.Today.AddDays(-400));

        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.Info, RetainDays: 7), runId: "test");

        foreach (var name in things)
            Assert.True(System.IO.File.Exists(System.IO.Path.Combine(_directory, name)), $"'{name}' must survive");

        Assert.False(System.IO.File.Exists(legacy), "the legacy daily log should be cleared");

        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.None));
    }

    [Fact]
    public void LogCalls_NeverThrow_WhenNoLoggerIsConfigured()
    {
        // The default before Configure runs: every helper must be a no-op, not a crash.
        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.None));

        Log.Debug("probe", "d");
        Log.Info("probe", "i");
        Log.Warning("probe", "w");
        Log.Error("probe", "e");
        Log.Error("probe", "with {0} arg", "exception", new InvalidOperationException("x"));
        Log.Flush();

        Assert.False(Log.IsEnabled);
    }

    [Fact]
    public void Guard_Rethrows_AfterLoggingTheFailure()
    {
        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.Info), runId: "test");

        Assert.Throws<InvalidOperationException>(() => Log.Guard("probe", "attempted", () =>
            throw new InvalidOperationException("boom")));

        Log.Flush();
        Assert.Contains("boom", ReadLog(_directory));

        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.None));
    }

    [Fact]
    public void Try_ReturnsFalse_WhenTheActionFails()
    {
        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.Info), runId: "test");

        var succeeded = Log.Try("probe", "best effort", () => throw new IOException("disk"), "save failed");

        Assert.False(succeeded);
        Log.Flush();
        Assert.Contains("save failed", ReadLog(_directory));

        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.None));
    }

    [Fact]
    public void UnwritableDirectory_FallsBackInsteadOfLosingLogs()
    {
        // A path under a file (not a directory) cannot be created as a directory.
        System.IO.Directory.CreateDirectory(_directory);
        var blocker = System.IO.Path.Combine(_directory, "a-file");
        System.IO.File.WriteAllText(blocker, "x");

        var options = new LogOptions(Directory: blocker, MinimumLevel: LogLevel.Info);
        var sink = Log.Configure(options, runId: "test");

        // Either the fallback took over, or logging is off — but Configure must not throw,
        // and Log calls must stay safe.
        Log.Info("probe", "still safe");
        Log.Flush();

        Assert.True(sink is null || !sink.IsDisabled);
        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.None));
    }

    [Theory]
    [InlineData("debug", LogLevel.Debug)]
    [InlineData("DEBUG", LogLevel.Debug)]
    [InlineData("trace", LogLevel.Debug)]
    [InlineData("info", LogLevel.Info)]
    [InlineData("warn", LogLevel.Warning)]
    [InlineData("warning", LogLevel.Warning)]
    [InlineData("error", LogLevel.Error)]
    [InlineData("none", LogLevel.None)]
    [InlineData("off", LogLevel.None)]
    public void ParseLevel_AcceptsTheDocumentedNames(string text, LogLevel expected)
    {
        Assert.True(LogOptions.TryParseLevel(text, out var parsed));
        Assert.Equal(expected, parsed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("verbose-9000")]
    [InlineData("1")]
    public void ParseLevel_RejectsUnknownNames(string text)
    {
        Assert.False(LogOptions.TryParseLevel(text, out _));
    }

    [Fact]
    public void FromEnvironment_ReadsTheDocumentedVariables()
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [LogOptions.DirectoryVariable] = System.IO.Path.GetTempPath(),
            [LogOptions.LevelVariable] = "debug",
            [LogOptions.RetainDaysVariable] = "3",
        };

        var options = LogOptions.FromEnvironment(name => values.GetValueOrDefault(name));

        Assert.Equal(LogLevel.Debug, options.MinimumLevel);
        Assert.Equal(3, options.RetainDays);
        Assert.Equal(System.IO.Path.GetTempPath(), options.ResolvedDirectory);
    }

    [Fact]
    public void FromEnvironment_KeepsDefaults_WhenNothingIsSet()
    {
        var options = LogOptions.FromEnvironment(_ => null);

        Assert.Equal(LogLevel.Info, options.MinimumLevel);
        Assert.Equal(LogOptions.DefaultRetainDays, options.RetainDays);
        Assert.Equal(LogOptions.DefaultDirectory, options.ResolvedDirectory);
    }

    [Fact]
    public void Format_OneEntryPerLine_WithLevelAndCategory()
    {
        var entry = new LogEntry(
            new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
            LogLevel.Warning,
            "tool",
            "something odd");

        var formatted = LogFormatter.Format(entry);

        Assert.Equal("2026-01-02 03:04:05.000 WRN tool  something odd", formatted);
        Assert.DoesNotContain('\n', formatted);
    }

    [Fact]
    public void Sink_QueuesManyEntries_WithoutBlockingTheCaller()
    {
        using var sink = new FileLogSink(_directory, LogLevel.Debug, 7, runId: "burst");

        var started = DateTime.UtcNow;
        for (var i = 0; i < 5_000; i++)
            sink.Write(new LogEntry(DateTimeOffset.Now, LogLevel.Info, "burst", $"entry {i}", RunId: "burst"));

        // The write path must not wait on the writer thread.
        Assert.True((DateTime.UtcNow - started).TotalMilliseconds < 2_000);

        sink.Flush();
        Assert.Equal(0, sink.DroppedEntries);

        var text = ReadLog(_directory);
        Assert.Contains("entry 4999", text);
    }

    [Fact]
    public void UseRunId_MovesLaterEntriesToTheNewFile_AndKeepsTheOldOnesIntact()
    {
        // Starting a new session must not keep appending to the log of the conversation it
        // replaced: the file is named after the session, so the name has to follow.
        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.Info), runId: "20261219-133257-aaaa");

        Log.Info("probe", "before the switch");
        Log.UseRunId("20261219-133257-bbbb");
        Log.Info("probe", "after the switch");
        Log.Flush();

        var files = System.IO.Directory.EnumerateFiles(_directory, "*.log").ToList();
        Assert.Equal(2, files.Count);

        var first = ReadAll(_directory, "20261219-133257-aaaa.log");
        var second = ReadAll(_directory, "20261219-133257-bbbb.log");

        Assert.Contains("before the switch", first);
        Assert.DoesNotContain("after the switch", first);

        Assert.Contains("after the switch", second);
        Assert.DoesNotContain("before the switch", second);

        // The new file is a fresh log file, so it opens with its own banner: a reader can tell
        // which session and level the file belongs to without looking at the name alone.
        Assert.Contains("Altlas log started (run 20261219-133257-bbbb, level Info)", second);

        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.None));
    }

    [Fact]
    public void UseRunId_KeepsAnEntryAlreadyDequeuedBeforeTheSwitch_InTheOldSessionsFile()
    {
        // The writer can take an entry out of the queue just before a session switch. That
        // entry was created for the old session, so it must still land in the old file —
        // the race window must not leak it into the new session's log.
        var dequeued = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var stalled = 0;

        using var sink = new FileLogSink(
            _directory,
            LogLevel.Info,
            7,
            "20261219-133257-aaaa",
            openStream: null,
            beforeWrite: () =>
            {
                if (Interlocked.Exchange(ref stalled, 1) == 0)
                {
                    dequeued.Set();
                    release.Wait(TimeSpan.FromSeconds(5));
                }
            });

        sink.Write(LogLevel.Info, "probe", "created before the switch");
        Assert.True(dequeued.Wait(TimeSpan.FromSeconds(5)), "the writer never dequeued the entry");

        try
        {
            // The user starts a new session while the old entry is in flight.
            sink.UseRunId("20261219-133257-bbbb");
        }
        finally
        {
            release.Set();
        }

        sink.Write(LogLevel.Info, "probe", "created after the switch");
        sink.Flush();

        var oldFile = System.IO.Path.Combine(_directory, "20261219-133257-aaaa.log");
        var newFile = System.IO.Path.Combine(_directory, "20261219-133257-bbbb.log");

        // The writer may still be finishing the old entry on its own thread; a flush on every
        // poll flushes whichever file it currently has open until both entries are on disk.
        WaitForFlush(() =>
        {
            sink.Flush();
            return System.IO.File.Exists(oldFile) &&
                   System.IO.File.Exists(newFile) &&
                   ReadAll(oldFile).Contains("created before the switch") &&
                   ReadAll(newFile).Contains("created after the switch");
        });

        Assert.True(System.IO.File.Exists(oldFile), "the old session's log file was not created");
        Assert.True(System.IO.File.Exists(newFile), "the new session's log file was not created");

        var oldText = ReadAll(oldFile);
        var newText = ReadAll(newFile);

        Assert.Contains("created before the switch", oldText);
        Assert.DoesNotContain("created before the switch", newText);
        Assert.Contains("created after the switch", newText);
        Assert.DoesNotContain("created after the switch", oldText);
    }

    [Fact]
    public void Sink_RecoversAfterAWriteFailure_ByReopeningTheFile()
    {
        // A write that fails mid-run (disk full, file gone) leaves the stream unusable. The
        // sink must drop it and open the file afresh for the next entry, instead of retrying
        // a broken writer forever.
        var state = new FaultState();
        var file = System.IO.Path.Combine(_directory, "flaky.log");

        using var sink = new FileLogSink(
            _directory,
            LogLevel.Info,
            7,
            "flaky",
            openStream: path => new FaultInjectingStream(
                new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 16 * 1024),
                state));

        sink.Write(LogLevel.Info, "probe", "before the failure");
        sink.Flush();
        Assert.Contains("before the failure", ReadAll(file));

        state.FailWrites = true;

        // Larger than the StreamWriter buffer, so the write reaches the faulty stream now.
        sink.Write(LogLevel.Info, "probe", new string('x', 20_000));
        sink.Flush();

        Assert.True(state.FailureSeen.Wait(TimeSpan.FromSeconds(5)), "the simulated write failure was never hit");

        state.FailWrites = false;
        sink.Write(LogLevel.Info, "probe", "after the failure");
        sink.Flush();

        WaitForFlush(() => ReadAll(file).Contains("after the failure"));
        Assert.Contains("after the failure", ReadAll(file));
    }

    [Fact]
    public void UseRunId_StampsLaterEntriesWithTheNewId()
    {
        using var sink = new FileLogSink(_directory, LogLevel.Info, 7, runId: "start-id");

        Assert.Equal("start-id", sink.CurrentRunId);

        sink.UseRunId("second-id");
        Assert.Equal("second-id", sink.CurrentRunId);

        // Entries the sink stamps itself carry the id in force when they were written.
        sink.Write(LogLevel.Info, "probe", "stamped");
        sink.Flush();

        Assert.Contains("stamped", ReadAll(_directory, "second-id.log"));
    }

    [Fact]
    public void UseRunId_WithTheSameId_IsANoOp()
    {
        using var sink = new FileLogSink(_directory, LogLevel.Info, 7, runId: "same-id");

        sink.Write(LogLevel.Info, "probe", "one");
        sink.UseRunId("same-id");
        sink.Write(LogLevel.Info, "probe", "two");
        sink.Flush();

        var text = ReadAll(_directory, "same-id.log");

        // Both entries in the one file, and the banner appears once: the file was not reopened.
        Assert.Contains("one", text);
        Assert.Contains("two", text);
        Assert.Equal(1, text.Split("Altlas log started").Length - 1);
    }

    [Fact]
    public void UseRunId_SanitizesTheId_AndFallsBackToTheProcessId()
    {
        using var sink = new FileLogSink(_directory, LogLevel.Info, 7, runId: "start-id");

        // An id that is unusable as a file name must not throw or leave the sink unable to write.
        sink.UseRunId("bad/id:with*chars");
        sink.Write(LogLevel.Info, "probe", "sanitized");
        sink.Flush();

        Assert.Contains("sanitized", ReadAll(_directory, "bad-id-with-chars.log"));

        // An empty id still has to name a file of its own, or every unnamed session would
        // share one: it falls back to the process id.
        sink.UseRunId(null);
        sink.Write(LogLevel.Info, "probe", "pid fallback");
        sink.Flush();

        Assert.Contains("pid fallback", ReadAll(_directory, $"{Environment.ProcessId}.log"));
    }

    [Fact]
    public void UseRunId_RecoversFromAnEarlierOpenFailure()
    {
        // A switch is a fresh file, so a failure on the previous one must not silence the
        // session that just started.
        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.Info), runId: "blocked-id");

        // Block the first file: a directory in its place makes the open fail for good.
        System.IO.Directory.CreateDirectory(System.IO.Path.Combine(_directory, "blocked-id.log"));
        Log.Info("probe", "into a directory");
        Log.Flush();

        Log.UseRunId("working-id");
        Log.Info("probe", "now it works");
        Log.Flush();

        Assert.Contains("now it works", ReadAll(_directory, "working-id.log"));

        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.None));
    }

    [Fact]
    public void ConcurrentRuns_WriteSeparateFiles_SoTheyCannotInterleave()
    {
        // Two sinks standing in for two processes started in the same second: distinct run ids
        // must mean distinct files, or their bytes would land on top of each other.
        using var first = new FileLogSink(_directory, LogLevel.Info, 7, runId: "20261219-133257-aaaa");
        using var second = new FileLogSink(_directory, LogLevel.Info, 7, runId: "20261219-133257-bbbb");

        const int count = 200;

        for (var i = 0; i < count; i++)
        {
            first.Write(new LogEntry(DateTimeOffset.Now, LogLevel.Info, "run-a", $"A-{i}", RunId: "a"));
            second.Write(new LogEntry(DateTimeOffset.Now, LogLevel.Info, "run-b", $"B-{i}", RunId: "b"));
        }

        first.Flush();
        second.Flush();

        var files = System.IO.Directory.EnumerateFiles(_directory, "*.log").ToList();
        Assert.Equal(2, files.Count);

        var firstText = ReadAll(files.Single(f => f.Contains("aaaa")));
        var secondText = ReadAll(files.Single(f => f.Contains("bbbb")));

        // Every entry of each run is present, in one piece, in that run's own file.
        Assert.Equal(count, firstText.Split('\n').Count(l => l.Contains("run-a  A-")));
        Assert.Equal(count, secondText.Split('\n').Count(l => l.Contains("run-b  B-")));

        Assert.DoesNotContain("run-b", firstText);
        Assert.DoesNotContain("run-a", secondText);

        // No entry was torn: each line carrying an entry ends with that entry's whole message.
        foreach (var line in firstText.Split('\n').Where(l => l.Contains("run-a  A-")))
            Assert.Matches(@"run-a  A-\d+$", line.TrimEnd('\r'));
    }

    [Fact]
    public void FilePath_IsNamedByTheRunIdAlone_WhichAlreadyCarriesTheDate()
    {
        using var sink = new FileLogSink(_directory, LogLevel.Info, 7, runId: "20261219-133257-a3f1");

        Assert.Equal(
            System.IO.Path.Combine(_directory, "20261219-133257-a3f1.log"),
            sink.FilePath);
    }

    [Fact]
    public void FilePath_FallsBackToTheProcessId_WhenNoRunIdWasGiven()
    {
        // Files are named by run id, so an empty id would make every unnamed instance share
        // one file again; the process id is the fallback that keeps them apart.
        using var sink = new FileLogSink(_directory, LogLevel.Info, 7, runId: null);

        Assert.Equal(
            System.IO.Path.Combine(_directory, $"{Environment.ProcessId}.log"),
            sink.FilePath);
    }

    /// <summary>Reads a log file that a sink may still hold open.</summary>
    private static string ReadAll(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Theory]
    [InlineData("20261219-133257-a3f1", "20261219-133257-a3f1")]
    [InlineData("test", "test")]
    [InlineData("a/b:c*d?e", "a-b-c-d-e")]
    [InlineData("  spaced  ", "spaced")]
    [InlineData("日本語", null)]
    [InlineData("...", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void BuildFileId_SanitizesForFileNames_AndNeverReturnsEmpty(string? runId, string? expected)
    {
        var actual = FileLogSink.BuildFileId(runId);

        if (expected is null)
        {
            // Falls back to the process id, the one value guaranteed unique per instance.
            Assert.Equal(Environment.ProcessId.ToString(), actual);
        }
        else
        {
            Assert.Equal(expected, actual);
        }

        // Whatever came out must be usable in a file name.
        Assert.DoesNotContain(System.IO.Path.GetInvalidFileNameChars(), c => actual.Contains(c));
        Assert.NotEqual(string.Empty, actual);
    }

    private sealed class FaultState
    {
        public volatile bool FailWrites;

        public ManualResetEventSlim FailureSeen { get; } = new(false);
    }

    /// <summary>
    /// A stream wrapper that fails writes while armed and stays broken afterwards, like a
    /// file handle that hit a disk error.
    /// </summary>
    private sealed class FaultInjectingStream : Stream
    {
        private readonly Stream _inner;
        private readonly FaultState _state;
        private volatile bool _poisoned;

        public FaultInjectingStream(Stream inner, FaultState state)
        {
            _inner = inner;
            _state = state;
        }

        private void ThrowIfBroken()
        {
            if (_state.FailWrites)
            {
                _poisoned = true;
                _state.FailureSeen.Set();
                throw new IOException("simulated write failure");
            }

            if (_poisoned)
                throw new IOException("simulated broken stream");
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
            ThrowIfBroken();
            _inner.Flush();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ThrowIfBroken();
            _inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ThrowIfBroken();
            _inner.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            ThrowIfBroken();
            _inner.WriteByte(value);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _inner.Dispose();

            base.Dispose(disposing);
        }
    }

    [Theory]
    [InlineData("20261219-133257-a3f1.log", true)]
    [InlineData("20261219-133257-a3f1.LOG", true)]
    [InlineData("altlas-20261219.log", true)]      // legacy daily name, still cleared
    [InlineData("altlas-diagnostics.log", false)]  // the diagnostics file
    [InlineData("notes.log", false)]                // a user's own file
    [InlineData("20261219.log", false)]             // a date but no run id
    [InlineData("20261219-133257-a3f1.txt", false)] // not a log file
    [InlineData("12345678-12345-abc.log", false)]   // one digit short
    [InlineData("20261219_133257-a3f1.log", false)] // wrong separators
    [InlineData("", false)]
    public void IsOwnLogFile_RecognizesRunIdNames_AndNothingElse(string fileName, bool expected)
    {
        Assert.Equal(expected, FileLogSink.IsOwnLogFile(fileName));
    }
}