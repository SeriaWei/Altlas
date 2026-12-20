using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Core.Logging;
using Altlas.Host;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// The log file is named after the session it describes, so a log and a session can be
/// matched by name — including after the user starts a new conversation mid-run.
/// </summary>
[Collection(ProcessGlobalCollection.Name)]
public class SessionLogNamingTests : IDisposable
{
    private readonly string _directory;

    public SessionLogNamingTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "altlas-session-log", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        Log.Configure(new LogOptions(Directory: _directory, MinimumLevel: LogLevel.None));

        try
        {
            if (Directory.Exists(_directory))
                Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A writer thread may still hold a file; temp is cleaned by the OS.
        }
    }

    private static AppConfig Config() => new()
    {
        DefaultModel = "test:test-model",
        Providers =
        {
            ["test"] = new ProviderConfig
            {
                BaseUrl = "http://127.0.0.1:9",
                ApiKey = "test",
                Models = { new ModelEntry { Id = "test-model" } },
            },
        },
    };

    /// <summary>
    /// A runtime whose session store lives in this test's directory, so a run never touches
    /// the real user's session history.
    /// </summary>
    private AgentRuntime NewRuntime(string? sessionId = null) => new(
        Config(),
        new ConfigLocation("test.json", "test"),
        new CredentialResolution([], UserAuthStore.Load("missing-test-auth.json")),
        _directory,
        sessionId: sessionId,
        store: new SessionStore(Path.Combine(_directory, "sessions")));

    private string LogDirectory => Path.Combine(_directory, "logs");

    /// <summary>Starts logging into this test's own log directory.</summary>
    private void StartLogging(string runId) =>
        Log.Configure(new LogOptions(Directory: LogDirectory, MinimumLevel: LogLevel.Info), runId: runId);

    private string LogFile(string runId) => Path.Combine(LogDirectory, runId + ".log");

    [Fact]
    public void Runtime_AdoptsTheIdItWasGiven_AndPointsTheLogAtIt()
    {
        StartLogging("placeholder");

        using var runtime = NewRuntime("20261219-133257-aaaa");

        Assert.Equal("20261219-133257-aaaa", runtime.SessionId);
        Assert.Equal("20261219-133257-aaaa", Log.CurrentRunId);

        Log.Info("probe", "into the session's file");
        Log.Flush();

        Assert.Contains("into the session's file", Read(LogFile("20261219-133257-aaaa")));
    }

    [Fact]
    public void Runtime_WithoutAnId_PicksOne_AndTheLogFollows()
    {
        StartLogging("placeholder");

        using var runtime = NewRuntime();

        Assert.NotNull(runtime.SessionId);

        // The id has the session shape, which is also the file-name shape.
        Assert.Matches(@"^\d{8}-\d{6}-[0-9a-f]{4}$", runtime.SessionId!);
        Assert.Equal(runtime.SessionId, Log.CurrentRunId);

        Log.Info("probe", "named after the session");
        Log.Flush();

        Assert.Contains("named after the session", Read(LogFile(runtime.SessionId!)));
    }

    [Fact]
    public void NewSession_MovesTheLogToTheNewSessionFile()
    {
        StartLogging("placeholder");

        using var runtime = NewRuntime();
        var first = runtime.SessionId!;

        Log.Info("probe", "belongs to the first session");
        Log.Flush();

        // /new: the answer to "does the log follow the new session?"
        runtime.NewSession(saveCurrent: false);
        var second = runtime.SessionId!;

        Assert.NotEqual(first, second);
        Assert.Equal(second, Log.CurrentRunId);

        Log.Info("probe", "belongs to the second session");
        Log.Flush();

        var firstText = Read(LogFile(first));
        var secondText = Read(LogFile(second));

        Assert.Contains("belongs to the first session", firstText);
        Assert.DoesNotContain("belongs to the second session", firstText);

        Assert.Contains("belongs to the second session", secondText);
        Assert.DoesNotContain("belongs to the first session", secondText);

        // The new file states its own identity, so it reads as one session's log on its own.
        Assert.Contains($"Altlas log started (run {second}", secondText);
    }

    [Fact]
    public void ResumeSession_MovesTheLogBackToThatSessionsFile()
    {
        StartLogging("placeholder");

        using var runtime = NewRuntime();
        var original = runtime.SessionId!;

        // Give the session something to save, then persist it.
        runtime.Session.AddUserMessage("hello");
        var saved = runtime.SaveSession();
        Assert.Equal(original, saved);

        // Start another conversation, then resume the first.
        runtime.NewSession(saveCurrent: false);
        Assert.NotEqual(original, runtime.SessionId);

        Assert.True(runtime.ResumeSession(saved));
        Assert.Equal(saved, runtime.SessionId);
        Assert.Equal(saved, Log.CurrentRunId);

        Log.Info("probe", "after resuming");
        Log.Flush();

        // The entry lands in the resumed session's file — the one its first run created.
        Assert.Contains("after resuming", Read(LogFile(saved)));
    }

    [Fact]
    public void Runtime_UsesTheIdItWasGiven_InsteadOfInventingOne()
    {
        // The CLI resolves the id before logging starts, so the first entries and the session
        // agree. A runtime handed that id must keep it.
        StartLogging("20261219-140000-cccc");

        using var runtime = NewRuntime("20261219-140000-cccc");

        Assert.Equal("20261219-140000-cccc", runtime.SessionId);

        // Saving does not rename it.
        runtime.Session.AddUserMessage("hello");
        Assert.Equal("20261219-140000-cccc", runtime.SaveSession());
        Assert.Equal("20261219-140000-cccc", Log.CurrentRunId);
    }

    private static string Read(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
