using Altlas.Cli;
using Altlas.Core;
using Altlas.Core.Logging;
using Altlas.Core.Configuration;
using Altlas.Tui;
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
        // The working directory is resolved first because it locates the session store, and the
        // session id is needed before logging starts: the log file is named after the session
        // it describes, so the two can be matched by name.
        var (workingDirectory, workspaceWarning) = ResolveWorkingDirectory(options.WorkingDirectory);
        var sessionId = ResolveSessionId(options, workingDirectory);

        // Logging comes first so every later step — including a failure to find the config —
        // is recorded. Configure supplies the run id and disables logging rather than throwing.
        var logOptions = Altlas.Core.Logging.LogOptions.FromEnvironment();

        if (options.NoLog)
            logOptions = logOptions with { MinimumLevel = Altlas.Core.Logging.LogLevel.None };
        else if (options.LogLevel is { } level &&
                 Altlas.Core.Logging.LogOptions.TryParseLevel(level, out var parsed))
            logOptions = logOptions with { MinimumLevel = parsed };

        Log.Configure(logOptions, runId: sessionId);
        Log.AttachShutdownFlush();

        if (workspaceWarning is not null)
            Log.Warning("app", workspaceWarning);

        Log.Info("app",
            $"Altlas starting | options: model={options.Model ?? "(config default)"} " +
            $"cwd={options.WorkingDirectory ?? "(current directory)"} " +
            $"prompt={(options.Prompt is null ? "(interactive)" : "one-shot")} " +
            $"config={options.ConfigPath ?? "(auto)"} " +
            $"resume={options.ResumeSession ?? (options.ContinueLatest ? "latest" : "(none)")} " +
            $"session={sessionId}");

        Log.Debug("app",
            "Console: ansi={0} unicode={1} interactive={2}",
            capabilities.Ansi.ToString(),
            capabilities.Unicode.ToString(),
            capabilities.Interactive.ToString());

        // Output before the REPL (help, configuration checks, one-shot runs) uses the ordinary
        // renderer. The interactive REPL swaps in the inline TUI once it is known to be needed.
        using var renderer = new SpectreRenderer(capabilities, Console.Out);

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
        Log.Info("app", $"Working directory: {workingDirectory}");

        // --- Configuration -----------------------------------------------------
        var location = ConfigLocator.Locate(options.ConfigPath, workingDirectory);
        if (location is null)
        {
            Log.Error("app", "No configuration file was found; exiting");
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
            Log.Error("app", $"Could not read '{location.Path}'", ex);
            renderer.Error($"Could not read '{location.Path}': {ex.Message}");
            return 1;
        }

        if (config.Providers.Count == 0)
        {
            Log.Error("app", $"'{location.Path}' defines no providers");
            renderer.Error($"'{location.Path}' defines no providers.");
            renderer.Info("Add a Providers section, or run 'altlas init' for a template.");
            return 1;
        }

        // --- Credentials -------------------------------------------------------
        var credentials = CredentialResolver.Resolve(config);

        foreach (var report in credentials.Reports)
        {
            // Where a key came from is the first thing to check on an auth failure. The key
            // value itself is never logged.
            Log.Info("auth",
                $"Provider '{report.ProviderId}': key source {report.Source}" +
                (report.Source == ApiKeySource.Environment ? $" (environment variable {report.VariableName})" : string.Empty));
        }

        foreach (var missing in credentials.MissingProviders)
            Log.Warning("auth", $"Provider '{missing}' has no API key configured");

        foreach (var warning in credentials.AuthStore.Warnings)
            Log.Warning("auth", warning);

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
                Log.Error("app", $"Model '{options.Model}' was requested but is not configured");
                renderer.Error($"Model '{options.Model}' not found.");
                renderer.Info("Available: " + string.Join(", ", config.GetAllModelRefs()));
                return 1;
            }

            Log.Info("app", $"Model overridden on the command line: {options.Model}");
            config.DefaultModel = options.Model;
        }

        // --- UI + runtime ------------------------------------------------------
        var history = new HistoryStore();

        // The interactive REPL runs inline: a live region at the bottom holds the prompt and
        // status, and output scrolls above it into the normal terminal scrollback. One-shot and
        // piped runs keep the ordinary line-oriented output.
        var useTui = capabilities.Interactive && capabilities.Ansi && string.IsNullOrWhiteSpace(options.Prompt);
        InputBroker? broker = null;
        TuiHost? host = null;
        IRenderer ui = renderer;
        IPrompt input = new PlainPrompt(Console.Out);
        if (useTui)
        {
            broker = new InputBroker();
            host = new TuiHost(broker, () => history.Entries, new Theme(capabilities));
            ui = new TuiRenderer(host, capabilities);
            input = broker;
        }

        // Safety net for the early returns below; disposing the host twice is harmless.
        using var hostLease = host;

        // The observer needs the todo list, which only exists once the runtime (and with
        // it the session) does: relay through a holder wired up right after construction.
        AgentRuntime? todoHolder = null;
        var toolObserver = new RendererToolObserver(ui, () => todoHolder?.Todos);

        AgentRuntime runtime;
        try
        {
            runtime = new AgentRuntime(
                config,
                location,
                credentials,
                workingDirectory,
                toolObserver: toolObserver,
                // A 429 backoff can take tens of seconds; announce it and tick the
                // remaining seconds on one live line instead of letting the turn look
                // frozen until the provider finally answers (or gives up).
                onRateLimitRetry: info => ui.RateLimitRetry(info),
                onToolProgress: info => ui.ToolProgress(info),
                sessionId: sessionId,
                commandApproval: new CliCommandApproval(ui, input),
                questionPrompt: new CliQuestionPrompt(ui, input));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Net.Http.HttpRequestException)
        {
            Log.Error("app", "Runtime could not be initialized", ex);
            host?.Dispose();
            renderer.Error(ex.Message);
            renderer.Info("Run /model inside Altlas to see what is configured.");
            return 1;
        }

        // Disposing the runtime terminates every background command it started, so a
        // detached dev server cannot outlive the CLI.
        using var runtimeLease = runtime;

        // The observer can now read the plan; from here on a todo tool prints the list.
        todoHolder = runtime;

        if (options.NoThinking)
        {
            runtime.ShowReasoning = false;
            runtime.Engine.ThinkingEffort = null;
        }

        // --- Session selection -------------------------------------------------
        using var repl = new Repl(ui, runtime, input, history, broker);

        // Resuming, the banner and the REPL print through the same renderer. In TUI mode they
        // run inside the live app so their output stays in order with the prompt.
        var showGoodbye = false;
        async Task<int> RunSessionAsync()
        {
            if (options.ResumeSession is { } resumeId)
            {
                if (!runtime.ResumeSession(resumeId))
                {
                    Log.Error("app", $"Session '{resumeId}' was not found");
                    ui.Error($"Session '{resumeId}' not found.");
                    return 1;
                }

                if (!options.Quiet)
                {
                    ui.Success($"Resumed session {resumeId}: {runtime.Session.OriginalHistory.Count} message(s)");
                    ui.RenderSession(runtime.Session);
                }
            }
            else if (options.ContinueLatest)
            {
                var latest = runtime.Store.Latest();
                if (latest is null)
                {
                    Log.Warning("app", "--continue was given but no saved session exists; starting fresh");
                    ui.Warn("No saved sessions found; starting fresh.");
                }
                else if (!string.Equals(latest.Id, runtime.SessionId, StringComparison.Ordinal))
                {
                    // ResolveSessionId already found the latest session unreadable and picked a
                    // fresh id before logging started, so there is nothing to resume.
                    Log.Warning("app", $"Could not load the most recent session '{latest.Id}'; starting fresh");
                    ui.Warn($"Could not load session '{latest.Id}'; starting fresh.");
                }
                else if (!runtime.ResumeSession(latest.Id))
                {
                    // The runtime adopted latest.Id at construction. If loading still fails, move
                    // to a fresh session so saving cannot overwrite the conversation that failed
                    // to load, and the log follows the session that is actually running.
                    runtime.NewSession();
                    Log.Warning("app", $"Could not load the most recent session '{latest.Id}'; starting fresh as '{runtime.SessionId}'");
                    ui.Warn($"Could not load session '{latest.Id}'; starting fresh.");
                }
                else if (!options.Quiet)
                {
                    ui.Success($"Continuing session {latest.Id}: {runtime.Session.OriginalHistory.Count} message(s)");
                    ui.RenderSession(runtime.Session);
                }
            }

            // --- One-shot prompt -----------------------------------------------
            if (!string.IsNullOrWhiteSpace(options.Prompt))
            {
                var outcome = await RunOneShotAsync(ui, runtime, options.Prompt);
                await SaveSessionAsync(ui, runtime, quiet: true);
                Log.Info("app", $"One-shot run finished with exit code {outcome}");
                return outcome;
            }

            if (!ui.Interactive)
            {
                Log.Info("app", "Standard input is not a terminal; reading commands from stdin");
                ui.Warn("Standard input is not a terminal; reading commands from stdin.");
                ui.Info("Shell commands that need confirmation will be blocked on non-interactive input; /undo reverts file changes.");
            }

            showGoodbye = true;
            var code = await repl.RunAsync();
            await SaveSessionAsync(ui, runtime, quiet: options.Quiet);
            return code;
        }

        int exitCode;
        if (host is null)
        {
            exitCode = await RunSessionAsync();
        }
        else
        {
            // Raw mode turns Ctrl+C into a key press rather than a process signal, so the host
            // forwards it to the REPL, which cancels the turn or exits as it would on a signal.
            host.CtrlCPressed = repl.RequestExit;
            exitCode = 1;
            host.Run(async () => { exitCode = await RunSessionAsync(); });
            // Leave the live region before printing the shutdown message so it stays in the
            // shell's normal scrollback.
            host.Dispose();
        }

        if (showGoodbye && !options.Quiet)
            renderer.WriteLine("Goodbye!");

        Log.Info("app", $"Altlas exiting with code {exitCode}");
        return exitCode;
    }

    private static async Task<int> RunOneShotAsync(IRenderer renderer, AgentRuntime runtime, string prompt)
    {
        runtime.Snapshots.BeginTurn();

        runtime.SetCallbacks(
            null,
            null,
            null,
            onEmptyResponseRetry: info => renderer.Warn(info.ToNotice()));

        try
        {
            var result = await runtime.Engine.RunTurnAsync(prompt);

            renderer.ThinkingEnded();
            renderer.AnswerEnded();
            renderer.TurnEnded();

            if (result.Cancelled)
            {
                Log.Warning("app", "The one-shot turn was cancelled");
                renderer.Warn("Turn cancelled.");
                return 130;
            }

            // An empty answer with no tool calls means the model said nothing usable.
            if (string.IsNullOrEmpty(result.Text) && result.ToolCalls == 0)
            {
                Log.Warning("app", "The model returned an empty response with no tool calls");
                return 1;
            }

            return 0;
        }
        catch (Exception ex)
        {
            Log.Error("app", "The one-shot turn failed", ex);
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
            Log.Error("app", "The session could not be saved", ex);
            renderer.Warn($"Could not save the session: {ex.Message}");
        }
    }

    /// <summary>
    /// Resolves the directory tools operate in. Returns the directory plus a warning to log
    /// once logging is up: this runs before logging starts, so it cannot log yet.
    /// </summary>
    private static (string Directory, string? Warning) ResolveWorkingDirectory(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
            return (Environment.CurrentDirectory, null);

        try
        {
            return (System.IO.Path.GetFullPath(requested), null);
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            // A bad -c value must not abort the run; the current directory is used instead.
            return (Environment.CurrentDirectory,
                $"The requested working directory '{requested}' is not usable ({ex.Message}); " +
                "using the current directory");
        }
    }

    /// <summary>
    /// Chooses the id of the session this run belongs to, so the log file is named after it.
    /// </summary>
    /// <remarks>
    /// A resumed session keeps its own id: the log then lands in that session's file, next to
    /// the log of the run that started it. Everything else gets a fresh id, chosen here rather
    /// than at the first save so entries from the very first line carry it.
    /// </remarks>
    private static string ResolveSessionId(CliOptions options, string workingDirectory)
    {
        if (options.ResumeSession is { } requested)
            return requested;

        if (options.ContinueLatest)
        {
            try
            {
                // Normalized the same way the runtime normalizes its base workspace, so both
                // resolve the same session directory.
                var store = new SessionStore(
                    workspaceDirectory: new WorkspaceContext(workingDirectory).BaseWorkspace);

                // Only adopt the latest session's id when the session can actually be
                // loaded: adopting an unreadable one would log startup into its file and
                // make the failure fallback save over it.
                var latest = store.Latest();
                if (latest is not null && store.Load(latest.Id) is not null)
                    return latest.Id;
            }
            catch (Exception ex) when (ex is System.IO.IOException or System.UnauthorizedAccessException)
            {
                // Falling back to a fresh id only costs a new session; it must not stop the run.
            }
        }

        return SessionStore.NewSessionId();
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
              --resume <id>          Resume a saved session
              --continue             Resume the most recent session
              --quiet                Suppress the banner and credential warnings
              --no-thinking          Disable reasoning output
              --no-color             Disable ANSI colors
              --config <path>        Use a specific configuration file
              --log-level <lvl>      Log verbosity: debug, info, warn, error, none
              --no-log               Disable file logging
            -h, --help               Show this help
            -v, --version            Show the version

            Logs are written to logs\<sessionId>.log beside the executable, one file per
            session (the id starts with the date, and matches the session's own name), so
            several instances can log at once without interfering and /new starts a new
            file. Set ALTLAS_LOG_DIR to relocate them, or use --log-level debug to record
            every tool call with its arguments and results.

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
