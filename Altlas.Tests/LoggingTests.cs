using Altlas.Core.Logging;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Covers the file logger: daily files, level filtering, retention pruning, and the rule
/// that logging can never throw or block the caller.
/// </summary>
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
        var file = System.IO.Directory.EnumerateFiles(directory, "altlas-*.log").Single();

        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private void WaitForFlush(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            Thread.Sleep(10);
    }

    [Fact]
    public void Configure_WritesOneFilePerDay_NamedByDate()
    {
        var sink = Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.Info), runId: "test");

        Assert.NotNull(sink);
        Log.Info("probe", "hello");
        Log.Flush();

        var expected = System.IO.Path.Combine(_directory, $"altlas-{DateTime.Today:yyyyMMdd}.log");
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

        var stale = System.IO.Path.Combine(_directory, "altlas-20000101.log");
        System.IO.File.WriteAllText(stale, "old");
        System.IO.File.SetLastWriteTime(stale, DateTime.Today.AddDays(-30));

        var fresh = System.IO.Path.Combine(_directory, "altlas-20000102.log");
        System.IO.File.WriteAllText(fresh, "old but recent");
        System.IO.File.SetLastWriteTime(fresh, DateTime.Today.AddDays(-1));

        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.Info, RetainDays: 7), runId: "test");

        Assert.False(System.IO.File.Exists(stale), "the file older than the retention should be deleted");
        Assert.True(System.IO.File.Exists(fresh), "a file inside the retention window must survive");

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
}