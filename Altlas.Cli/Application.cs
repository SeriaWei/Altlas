using Altlas.Cli;
using Altlas.Core.Configuration;
using Altlas.Ui;

namespace Altlas.Cli;

/// <summary>
/// Application bootstrapping: parses options, loads configuration, wires up the runtime,
/// and starts the REPL or one-shot mode. Extracted from Program to keep top-level
/// statements minimal.
/// </summary>
public static class Application
{
    /// <summary>
    /// Runs the application with the given console capabilities and CLI options.
    /// </summary>
    public static async Task<int> RunAsync(ConsoleCapabilities capabilities, CliOptions options)
    {
        using var renderer = new SpectreRenderer(capabilities);

        if (options.ShowHelp)
        {
            PrintUsage();
            return 0;
        }

        if (options.ShowVersion)
        {
            Console.WriteLine("Altlas Agent 0.2.0");
            return 0;
        }

        // --- Working directory -------------------------------------------------
        var workingDirectory = ResolveWorkingDirectory(options.WorkingDirectory);

        // --- Configuration -----------------------------------------------------
        var location = ConfigLocator.Locate(options.ConfigPath, workingDirectory);
        if (location is null)
        {
            renderer.Error("No configuration file found.");
            renderer.WriteLine($"Looked in:");
            renderer.WriteLine($"  {workingDirectory}\\appsettings.json");
            renderer.WriteLine($"  {workingDirectory}\\altlas.json");
            renderer.WriteLine($"  {ConfigLocator.UserConfigPath}");
            renderer.WriteLine();
            renderer.Info("Create one with:  altlas init");
            return 1;
        }

        AppConfig config;
        try
        {
            config = ConfigLocator.Load(location);
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.Text.Json.JsonException or InvalidOperationException)
        {
            renderer.Error($"Could not read '{location.Path}': {ex.Message}");
            return 1;
        }

        if (config.Providers.Count == 0)
        {
            renderer.Error($"'{location.Path}' defines no providers.");
            renderer.Info("Add a Providers section, or run 'altlas init' for a template.");
            return 1;
        }

        // --- Credentials -------------------------------------------------------
        var credentials = CredentialResolver.Resolve(config);
        if (!options.Quiet)
        {
            foreach (var warning in credentials.Warnings)
                renderer.Warn(warning);
        }

        // --- Model override ----------------------------------------------------
        if (!string.IsNullOrWhiteSpace(options.Model))
        {
            if (config.ResolveModelWithProvider(options.Model) is null)
            {
                renderer.Error($"Model '{options.Model}' not found.");
                renderer.Info("Available: " + string.Join(", ", config.GetAllModelRefs()));
                return 1;
            }

            config.DefaultModel = options.Model;
        }

        // --- UI + runtime ------------------------------------------------------
        var history = new HistoryStore();
        using var editor = new LineEditor(capabilities, renderer.Theme, history: history);

        AgentRuntime runtime;
        try
        {
            runtime = new AgentRuntime(
                config,
                location,
                credentials,
                workingDirectory,
                toolObserver: new RendererToolObserver(renderer),
                // A 429 backoff can take tens of seconds; announce it and tick the
                // remaining seconds on one live line instead of letting the turn look
                // frozen until the provider finally answers (or gives up).
                onRateLimitRetry: info => renderer.RateLimitRetry(info));
        }
        catch (InvalidOperationException ex)
        {
            renderer.Error(ex.Message);
            renderer.Info("Run /model inside Altlas to see what is configured.");
            return 1;
        }

        // Disposing the runtime terminates every background command it started, so a
        // detached dev server cannot outlive the CLI.
        using var runtimeLease = runtime;

        if (options.NoThinking)
        {
            runtime.ShowReasoning = false;
            runtime.Engine.ThinkingEffort = null;
        }

        // --- Session selection -------------------------------------------------
        using var repl = new Repl(renderer, runtime, editor, history);

        if (options.ResumeSession is { } sessionId)
        {
            if (!runtime.ResumeSession(sessionId))
            {
                renderer.Error($"Session '{sessionId}' not found.");
                return 1;
            }

            if (!options.Quiet)
            {
                renderer.Success($"Resumed session {sessionId}: {runtime.Session.OriginalHistory.Count} message(s)");
                renderer.RenderSession(runtime.Session);
            }
        }
        else if (options.ContinueLatest)
        {
            var latest = runtime.Store.Latest();
            if (latest is null)
                renderer.Warn("No saved sessions found; starting fresh.");
            else if (!runtime.ResumeSession(latest.Id))
                renderer.Warn($"Could not load session '{latest.Id}'; starting fresh.");
            else if (!options.Quiet)
            {
                renderer.Success($"Continuing session {latest.Id}: {runtime.Session.OriginalHistory.Count} message(s)");
                renderer.RenderSession(runtime.Session);
            }
        }

        if (!options.Quiet)
            repl.ShowBanner();

        // --- One-shot prompt ---------------------------------------------------
        if (!string.IsNullOrWhiteSpace(options.Prompt))
        {
            var outcome = await RunOneShotAsync(renderer, runtime, options.Prompt);
            await SaveSessionAsync(renderer, runtime, quiet: true);
            return outcome;
        }

        if (!renderer.Interactive)
        {
            renderer.Warn("Standard input is not a terminal; reading commands from stdin.");
            renderer.Info("Tools run without confirmation; /undo reverts file changes.");
        }

        var code = await repl.RunAsync();
        await SaveSessionAsync(renderer, runtime, quiet: options.Quiet);

        if (!options.Quiet)
            renderer.WriteLine("Goodbye!");

        return code;
    }

    private static async Task<int> RunOneShotAsync(IRenderer renderer, AgentRuntime runtime, string prompt)
    {
        runtime.Snapshots.BeginTurn();

        try
        {
            var result = await runtime.Engine.RunTurnAsync(prompt);

            renderer.ThinkingEnded();
            renderer.AnswerEnded();
            renderer.TurnEnded();

            if (result.Cancelled)
            {
                renderer.Warn("Turn cancelled.");
                return 130;
            }

            return string.IsNullOrEmpty(result.Text) && result.ToolCalls == 0 ? 1 : 0;
        }
        catch (Exception ex)
        {
            renderer.Error($"{ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    private static async Task SaveSessionAsync(IRenderer renderer, AgentRuntime runtime, bool quiet)
    {
        if (runtime.Session.OriginalHistory.Count == 0)
            return;

        try
        {
            var id = runtime.SaveSession();
            if (!quiet)
                renderer.Info($"Session saved: {id}");
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.UnauthorizedAccessException)
        {
            renderer.Warn($"Could not save the session: {ex.Message}");
        }
    }

    private static string ResolveWorkingDirectory(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
            return Environment.CurrentDirectory;

        try
        {
            return System.IO.Path.GetFullPath(requested);
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return Environment.CurrentDirectory;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Altlas Agent 0.2.0 - a general purpose AI agent CLI

            Usage:
              altlas [options] [prompt]
              altlas init [--force]

            Options:
              -m, --model <ref>      Model to use (provider:model)
              -c, --cwd <dir>        Working directory for file tools
              -p, --prompt <text>    Run a single turn and exit
                  --resume <id>      Resume a saved session
                  --continue         Resume the most recent session
                  --quiet            Suppress the banner and credential warnings
                  --no-thinking      Disable reasoning output
                  --no-color         Disable ANSI colors
                  --config <path>    Use a specific configuration file
              -h, --help             Show this help
              -v, --version          Show the version

            Examples:
              altlas                                  interactive session
              altlas -p "summarize README.md"         one-shot
              altlas -m deepseek:deepseek-chat        pick a model
              altlas --continue                       pick up where you left off
              altlas init                             write ~/.altlas/config.json

            In the REPL, type /help for commands. Anything that is not a command is sent
            to the model.
            """);
    }
}
