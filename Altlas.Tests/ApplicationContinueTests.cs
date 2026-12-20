using Altlas.Cli;
using Altlas.Core;
using Altlas.Core.Logging;
using Altlas.Ui;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Covers how the CLI resolves the session a run belongs to before logging starts, in
/// particular the --continue fallback when the latest session cannot be loaded.
/// </summary>
[Collection(ProcessGlobalCollection.Name)]
public sealed class ApplicationContinueTests : IDisposable
{
    private const string CorruptId = "20250101-000000-bad0";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "altlas-application-continue", Guid.NewGuid().ToString("N"));

    private readonly string? _previousHome = Environment.GetEnvironmentVariable("ALTLAS_HOME");
    private readonly string? _previousLogDir = Environment.GetEnvironmentVariable(LogOptions.DirectoryVariable);

    public ApplicationContinueTests()
    {
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable("ALTLAS_HOME", Path.Combine(_root, "home"));
        Environment.SetEnvironmentVariable(LogOptions.DirectoryVariable, Path.Combine(_root, "logs"));
    }

    public void Dispose()
    {
        Log.Configure(new LogOptions(Directory: Path.Combine(_root, "logs"), MinimumLevel: LogLevel.None));

        Environment.SetEnvironmentVariable("ALTLAS_HOME", _previousHome);
        Environment.SetEnvironmentVariable(LogOptions.DirectoryVariable, _previousLogDir);

        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // The log writer may still hold a file; temp is cleaned by the OS.
        }
    }

    private static string OkBody =>
        """{"id":"1","object":"chat.completion","created":0,"model":"test","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}""";

    [Fact]
    public async Task Continue_WhenLatestSessionCannotBeLoaded_StartsAFreshId_AndDoesNotOverwriteIt()
    {
        using var server = new FakeOpenAiEndpoint(0, string.Empty, OkBody) { Streaming = true };
        server.Start();

        var workspace = Path.Combine(_root, "workspace");
        Directory.CreateDirectory(workspace);

        var configPath = Path.Combine(_root, "config.json");
        File.WriteAllText(configPath, $$"""
            {
              "Providers": {
                "test": {
                  "BaseUrl": "{{server.Url}}",
                  "ApiKey": "test",
                  "Models": [ { "Id": "test-model", "Name": "Test", "MaxContextTokens": 128000 } ]
                }
              },
              "DefaultModel": "test:test-model",
              "CompressionThreshold": 0.7,
              "WorkingDirectory": "."
            }
            """);

        // A session file that List() reports as the latest, but Load() rejects: every line
        // is damaged. --continue picks it as the target and then fails to resume it.
        var store = new SessionStore(workspaceDirectory: new WorkspaceContext(workspace).BaseWorkspace);
        Directory.CreateDirectory(store.DirectoryPath);
        var corruptPath = Path.Combine(store.DirectoryPath, CorruptId + ".jsonl");
        const string corruptContent = "this is not a session line\nneither is this\n";
        File.WriteAllText(corruptPath, corruptContent);

        // The CLI renders through Console.Out/Error; keep its banner, warning and one-shot
        // answer out of the test log. Restored in finally so later tests still see the console.
        var originalOut = Console.Out;
        var originalError = Console.Error;
        int code;
        try
        {
            Console.SetOut(TextWriter.Null);
            Console.SetError(TextWriter.Null);
            code = await Application.RunAsync(
                ConsoleCapabilities.Plain,
                new CliOptions(
                    Prompt: "hi",
                    WorkingDirectory: workspace,
                    ConfigPath: configPath,
                    ContinueLatest: true,
                    Quiet: true));
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }

        Assert.Equal(0, code);

        // Starting fresh must not reuse the failed session's id: doing so would overwrite the
        // file the user was trying to continue, and would keep logging into its log file.
        Assert.Equal(corruptContent, File.ReadAllText(corruptPath));

        var sessions = store.List();
        Assert.Equal(2, sessions.Count);
        Assert.Contains(sessions, s => s.Id != CorruptId);

        var corruptLog = Path.Combine(_root, "logs", CorruptId + ".log");
        Assert.False(File.Exists(corruptLog), "startup must not open a log file named after a session it cannot load");
    }
}
