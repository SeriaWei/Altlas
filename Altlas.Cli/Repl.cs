using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Ui;

namespace Altlas.Cli;

/// <summary>
/// The interactive loop: reads a line, dispatches commands, runs agent turns, and keeps
/// the user informed about state (model, thinking level, context usage) at all times.
/// </summary>
public sealed class Repl : IDisposable
{
    private const string Version = "0.2.0";

    private readonly IRenderer _renderer;
    private readonly LineEditor _editor;
    private readonly AgentRuntime _runtime;
    private readonly CommandRegistry _commands;
    private readonly HistoryStore _history;

    private CancellationTokenSource? _turnCts;
    private volatile bool _cancelRequested;
    private string? _lastStatusKey;
    private bool _disposed;

    public Repl(IRenderer renderer, AgentRuntime runtime, LineEditor editor, HistoryStore history)
    {
        _renderer = renderer;
        _runtime = runtime;
        _history = history;
        _editor = editor;
        _editor.CancelRequested = () => _cancelRequested;

        runtime.SetCallbacks(
            onThinking: chunk => _renderer.ThinkingChunk(chunk),
            onText: chunk => _renderer.AnswerChunk(chunk),
            onCompression: report => _renderer.Info(
                $"Compacted history: {report.MessagesBefore} -> {report.MessagesAfter} messages, " +
                $"~{report.TokensBefore:N0} -> ~{report.TokensAfter:N0} tokens"));

        _commands = BuildCommands();
    }

    /// <summary>Prints the welcome banner.</summary>
    public void ShowBanner()
    {
        var report = AgentsMdLoader.LoadReport(_runtime.WorkingDirectory);

        _renderer.Banner(new BannerInfo(
            Title: "Altlas Agent",
            Version: Version,
            Model: _runtime.Model.DisplayName,
            ModelRef: _runtime.ModelRef,
            Thinking: _runtime.ThinkingEffort ?? "off",
            WorkingDirectory: _runtime.WorkingDirectory,
            Tools: _runtime.Tools.Select(t => t.Tool.Name).ToList(),
            Instructions: report.Found
                ? $"AGENTS.md ({report.FileCount} file{(report.FileCount == 1 ? "" : "s")}, {report.Characters / 1024.0:0.#} KB)"
                : "runtime environment only",
            ConfigPath: _runtime.ConfigLocation.Path));
    }

    /// <summary>Runs the read-eval-print loop until the user exits.</summary>
    public async Task<int> RunAsync()
    {
        Console.CancelKeyPress += OnCancelKeyPress;

        try
        {
            while (true)
            {
                MaybePrintStatus();

                var read = _editor.Read(_renderer.Theme.Prompt, complete: CompleteInput);
                _cancelRequested = false;

                if (read.Status == LineReadStatus.Eof)
                {
                    _renderer.WriteLine();
                    break;
                }

                if (read.Status == LineReadStatus.Cancelled)
                {
                    _renderer.Warn("Cancelled. Type /exit to quit.");
                    continue;
                }

                var input = read.Text.Trim();
                if (input.Length == 0)
                    continue;

                _history.Add(input);

                if (input[0] == '/')
                {
                    var outcome = await DispatchAsync(input[1..]);
                    if (outcome == CommandOutcome.Exit)
                        break;

                    continue;
                }

                var outcomeForBare = await TryRunBareCommandAsync(input);
                if (outcomeForBare is not null)
                {
                    if (outcomeForBare == CommandOutcome.Exit)
                        break;

                    continue;
                }

                await RunTurnAsync(input);
            }
        }
        finally
        {
            Console.CancelKeyPress -= OnCancelKeyPress;
        }

        return 0;
    }

    // ------------------------------------------------------------- turn handling

    private async Task RunTurnAsync(string input)
    {
        _runtime.Snapshots.BeginTurn();
        _turnCts = new CancellationTokenSource();

        _renderer.TurnStarted();

        try
        {
            var result = await _runtime.Engine.RunTurnAsync(input, _turnCts.Token);

            _renderer.ThinkingEnded();
            _renderer.AnswerEnded();
            _renderer.TurnEnded();

            if (result.Cancelled)
            {
                _renderer.Warn("Turn cancelled.");
            }
            else if (result.Text.Length == 0 && result.ToolCalls == 0)
            {
                _renderer.Info("The model returned an empty response.");
            }
        }
        catch (OperationCanceledException)
        {
            _renderer.ThinkingEnded();
            _renderer.AnswerEnded();
            _renderer.TurnEnded();
            _renderer.Warn("Turn cancelled.");
        }
        catch (Exception ex)
        {
            _renderer.ThinkingEnded();
            _renderer.AnswerEnded();
            _renderer.TurnEnded();
            _renderer.Error($"{ex.GetType().Name}: {ex.Message}");
            _renderer.Info("Run /config to inspect the active configuration, or /help for commands.");
        }
        finally
        {
            _turnCts.Dispose();
            _turnCts = null;
        }
    }

    private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;

        if (_turnCts is { } cts && !cts.IsCancellationRequested)
        {
            _cancelRequested = true;
            cts.Cancel();
            return;
        }

        // A second Ctrl+C while idle (or right after a cancel) leaves the REPL.
        _cancelRequested = true;
        _renderer.WriteLine();
        _renderer.Warn("Interrupted. Type /exit to quit, or press Enter to continue.");
    }

    // ---------------------------------------------------------------- dispatching

    private async Task<CommandOutcome> DispatchAsync(string expression)
    {
        var parts = Tokenize(expression);
        if (parts.Count == 0)
            return CommandOutcome.Continue;

        var name = parts[0];
        var command = _commands.Find(name);

        if (command is null)
        {
            var suggestion = _commands.Suggest(name);
            _renderer.Error(suggestion is null
                ? $"Unknown command '/{name}'. Type /help for the list."
                : $"Unknown command '/{name}'. Did you mean /{suggestion.Name}?");
            return CommandOutcome.Continue;
        }

        var context = new CommandContext(
            _renderer,
            _runtime,
            _editor,
            parts.Skip(1).ToList());

        try
        {
            return await command.Handler(context);
        }
        catch (OperationCanceledException)
        {
            _renderer.Warn("Cancelled.");
            return CommandOutcome.Continue;
        }
        catch (Exception ex)
        {
            _renderer.Error($"/{command.Name} failed: {ex.GetType().Name}: {ex.Message}");
            return CommandOutcome.Continue;
        }
    }

    /// <summary>
    /// Handles a bare word that exactly matches a command ("help", "model", "undo", ...).
    /// Anything else is a prompt for the model. Returns null when the input is prose.
    /// </summary>
    private async Task<CommandOutcome?> TryRunBareCommandAsync(string input)
    {
        var spaceIndex = input.IndexOf(' ');
        var first = spaceIndex < 0 ? input : input[..spaceIndex];
        var command = _commands.Find(first);

        if (command is null)
        {
            // Nudge on obvious typos, but still send the text to the model.
            if (input.Length <= 16)
            {
                var suggestion = _commands.Suggest(first);
                if (suggestion is not null)
                    _renderer.Info($"Tip: '/{suggestion.Name}' is a command. Sending your text to the model.");
            }

            return null;
        }

        // Commands without arguments only fire on an exact match, so prose such as
        // "help me refactor this" still reaches the model.
        var takesArguments = !string.IsNullOrEmpty(command.Usage);
        var exactMatch = spaceIndex < 0;

        if (!exactMatch && !takesArguments)
            return null;

        var args = spaceIndex < 0
            ? Array.Empty<string>()
            : Tokenize(input[(spaceIndex + 1)..]).ToArray();

        return await DispatchAsync(string.Join(' ', new[] { command.Name }.Concat(args)));
    }

    private static List<string> Tokenize(string expression)
    {
        var parts = new List<string>();
        var current = new System.Text.StringBuilder();
        var quote = '\0';

        foreach (var c in expression)
        {
            if (quote != '\0')
            {
                if (c == quote)
                    quote = '\0';
                else
                    current.Append(c);
                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    parts.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(c);
        }

        if (current.Length > 0)
            parts.Add(current.ToString());

        return parts;
    }

    // ----------------------------------------------------------------- completion

    private IEnumerable<string> CompleteInput(string word)
    {
        var spaceIndex = word.IndexOf(' ');

        if (spaceIndex < 0)
            return _commands.Names.Where(n => n.StartsWith(word, StringComparison.OrdinalIgnoreCase));

        var head = word[..spaceIndex];
        var tail = word[(spaceIndex + 1)..];
        var command = _commands.Find(head);

        return command?.Complete?.Invoke(tail) ?? Array.Empty<string>();
    }

    // ------------------------------------------------------------------- status

    private void MaybePrintStatus()
    {
        var session = _runtime.Session;
        var key = $"{_runtime.ModelRef}|{_runtime.ThinkingEffort}|{session.EstimatedTokens / 1000}|{session.IsCompressed}";

        if (key == _lastStatusKey)
            return;

        _lastStatusKey = key;

        var usage = session.UsageRatio * 100;
        var parts = new List<string>
        {
            _runtime.ModelRef,
            $"think:{_runtime.ThinkingEffort ?? "off"}",
            $"ctx:{usage:0.#}%",
        };

        if (session.IsCompressed)
            parts.Add("compacted");

        var line = string.Join(" · ", parts) + $" · {_runtime.WorkingDirectory}";
        _renderer.WriteLine(_renderer.Capabilities.Ansi ? Ansi.Gray(line) : line);
    }

    // ------------------------------------------------------------------ commands

    private CommandRegistry BuildCommands()
    {
        var registry = new CommandRegistry();

        registry.Register(new Command(
            "help", ["?", "commands"],
            "Show available commands",
            "",
            _ => { PrintHelp(); return Task.FromResult(CommandOutcome.Continue); },
            word => registry.Names.Where(n => n.StartsWith(word, StringComparison.OrdinalIgnoreCase))));

        registry.Register(new Command(
            "clear", ["reset", "new"],
            "Clear the conversation",
            "",
            ctx =>
            {
                ctx.Runtime.NewSession();
                ctx.Renderer.Success("Session cleared.");
                return Task.FromResult(CommandOutcome.Continue);
            }));

        registry.Register(new Command(
            "history", ["hist"],
            "Show the conversation history",
            "",
            ctx =>
            {
                var messages = ctx.Runtime.Session.OriginalHistory;
                if (messages.Count == 0)
                {
                    ctx.Renderer.Info("No messages yet.");
                    return Task.FromResult(CommandOutcome.Continue);
                }

                var rows = messages
                    .Select((m, i) => new[]
                    {
                        i.ToString(),
                        m.Role.Value,
                        Truncate(SessionManager.Describe(m).Replace("\n", " "), 120),
                    })
                    .ToList<IReadOnlyList<string>>();

                ctx.Renderer.Table("Conversation history", ["#", "Role", "Text"], rows);
                return Task.FromResult(CommandOutcome.Continue);
            }));

        registry.Register(new Command(
            "model", ["m"],
            "Show or switch the model",
            "[provider:model]",
            ctx =>
            {
                if (ctx.Arguments.Count == 0)
                {
                    PrintModels(ctx);
                    return Task.FromResult(CommandOutcome.Continue);
                }

                var reference = ctx.Arguments[0];
                if (!ctx.Runtime.TrySelectModel(reference, out var error))
                {
                    ctx.Renderer.Error(error ?? "Unknown model.");
                    return Task.FromResult(CommandOutcome.Continue);
                }

                ctx.Renderer.Success($"Switched to {_runtime.ModelRef} ({_runtime.Model.DisplayName})");
                ctx.Renderer.Info($"Thinking effort: {_runtime.ThinkingEffort ?? "off"} · context {_runtime.Model.EffectiveMaxContextTokens:N0} tokens");
                return Task.FromResult(CommandOutcome.Continue);
            },
            word => _runtime.Config.GetAllModelRefs()
                .Where(r => r.Contains(word, StringComparison.OrdinalIgnoreCase))));

        registry.Register(new Command(
            "thinking", ["think", "t"],
            "Show or set the reasoning effort",
            "[off|minimal|low|medium|high|xhigh|max]",
            ctx =>
            {
                var levels = new[] { "off", "none", "minimal", "low", "medium", "high", "xhigh", "max" };

                if (ctx.Arguments.Count == 0)
                {
                    ctx.Renderer.Info($"Thinking effort: {_runtime.ThinkingEffort ?? "off"}");
                    return Task.FromResult(CommandOutcome.Continue);
                }

                var level = ctx.Arguments[0].ToLowerInvariant();
                if (!levels.Contains(level))
                {
                    ctx.Renderer.Error($"Invalid level '{level}'. Use: off, minimal, low, medium, high, xhigh, max.");
                    return Task.FromResult(CommandOutcome.Continue);
                }

                _runtime.Engine.ThinkingEffort = level is "off" or "none" ? null : level;
                ctx.Renderer.Success($"Thinking effort: {_runtime.ThinkingEffort ?? "off"}");
                return Task.FromResult(CommandOutcome.Continue);
            },
            word => new[] { "off", "minimal", "low", "medium", "high", "xhigh", "max" }
                .Where(l => l.StartsWith(word, StringComparison.OrdinalIgnoreCase))));

        registry.Register(new Command(
            "agents", ["instructions"],
            "Reload instructions from AGENTS.md",
            "",
            ctx =>
            {
                var report = ctx.Runtime.ReloadInstructions();
                ctx.Renderer.Success(report.Found
                    ? $"Instructions reloaded: {report.FileCount} AGENTS.md file(s), {report.Characters:N0} characters"
                    : "No AGENTS.md found - instructions contain only the runtime environment block");
                return Task.FromResult(CommandOutcome.Continue);
            }));

        registry.Register(new Command(
            "context", ["ctx"],
            "Show context window usage",
            "",
            ctx =>
            {
                var session = ctx.Runtime.Session;
                var rows = new List<IReadOnlyList<string>>
                {
                    new[] { "Messages", session.CompressedHistory.Count.ToString(), session.OriginalHistory.Count.ToString() },
                    new[] { "Estimated tokens", $"{session.EstimatedTokens:N0}", $"{session.MaxContextTokens:N0}" },
                    new[] { "Usage", $"{session.UsageRatio * 100:0.#}%", $"{session.CompressionThreshold * 100:0.#}% threshold" },
                    new[] { "Compressions", session.CompressionCount.ToString(), session.IsCompressed ? "summary active" : "none" },
                };

                ctx.Renderer.Table("Context (compressed history / total)", ["", "Value", "Limit"], rows);
                return Task.FromResult(CommandOutcome.Continue);
            }));

        registry.Register(new Command(
            "compact", ["compress"],
            "Compress the conversation now",
            "",
            async ctx =>
            {
                if (ctx.Runtime.Session.CompressedHistory.Count == 0)
                {
                    ctx.Renderer.Info("Nothing to compact.");
                    return CommandOutcome.Continue;
                }

                ctx.Renderer.Info("Compacting...");
                var report = await ctx.Runtime.Session.CompressAsync(ctx.Runtime.ChatClient);
                ctx.Renderer.Success(
                    $"Compacted {report.MessagesBefore} -> {report.MessagesAfter} messages, " +
                    $"~{report.TokensBefore:N0} -> ~{report.TokensAfter:N0} tokens (saved ~{report.TokensSaved:N0})");
                return CommandOutcome.Continue;
            }));

        registry.Register(new Command(
            "tools", ["tool"],
            "List the tools available to the agent",
            "",
            ctx =>
            {
                var rows = ctx.Runtime.Tools
                    .Select(t => new[]
                    {
                        t.Tool.Name,
                        ToolPolicy.IsMutating(t.Tool.Name) ? "yes" : "no",
                        Truncate(t.Tool.Description ?? "", 60),
                    })
                    .ToList<IReadOnlyList<string>>();

                ctx.Renderer.Table("Tools", ["Tool", "Modifies files", "Description"], rows);

                return Task.FromResult(CommandOutcome.Continue);
            }));

        registry.Register(new Command(
            "undo", ["revert"],
            "Undo the file changes made in the last turn",
            "",
            ctx =>
            {
                if (!ctx.Runtime.Snapshots.CanUndo)
                {
                    ctx.Renderer.Info("Nothing to undo.");
                    return Task.FromResult(CommandOutcome.Continue);
                }

                var restored = ctx.Runtime.Snapshots.UndoLastTurn();
                ctx.Renderer.Success(restored.Count == 0
                    ? "Nothing to undo."
                    : $"Reverted {restored.Count} file(s):");

                foreach (var path in restored)
                    ctx.Renderer.WriteLine("  " + path);

                return Task.FromResult(CommandOutcome.Continue);
            }));

        registry.Register(new Command(
            "save", ["persist"],
            "Save the current session",
            "[id]",
            ctx =>
            {
                var id = ctx.Runtime.SaveSession(ctx.Arguments.Count > 0 ? ctx.Arguments[0] : null);
                ctx.Renderer.Success($"Session saved: {id}");
                ctx.Renderer.Info($"Location: {Path.Combine(ctx.Runtime.Store.DirectoryPath, id + ".jsonl")}");
                return Task.FromResult(CommandOutcome.Continue);
            }));

        registry.Register(new Command(
            "resume", ["load", "open"],
            "List or resume a saved session",
            "[id]",
            ctx =>
            {
                if (ctx.Arguments.Count == 0)
                {
                    PrintSessions(ctx);
                    return Task.FromResult(CommandOutcome.Continue);
                }

                var id = ctx.Arguments[0];
                if (!ctx.Runtime.ResumeSession(id))
                {
                    ctx.Renderer.Error($"Session '{id}' not found in {ctx.Runtime.Store.DirectoryPath}");
                    return Task.FromResult(CommandOutcome.Continue);
                }

                ctx.Renderer.Success(
                    $"Resumed session {id}: {ctx.Runtime.Session.OriginalHistory.Count} message(s), " +
                    $"~{ctx.Runtime.Session.EstimatedTokens:N0} tokens");
                return Task.FromResult(CommandOutcome.Continue);
            },
            word => _runtime.Store.List().Select(s => s.Id)
                .Where(id => id.StartsWith(word, StringComparison.OrdinalIgnoreCase))));

        registry.Register(new Command(
            "sessions", ["ls"],
            "List saved sessions",
            "",
            ctx =>
            {
                PrintSessions(ctx);
                return Task.FromResult(CommandOutcome.Continue);
            }));

        registry.Register(new Command(
            "config", ["settings"],
            "Show the active configuration",
            "",
            ctx =>
            {
                ctx.Renderer.Rule("Configuration");
                ctx.Renderer.WriteLine($"  config file : {ctx.Runtime.ConfigLocation.Path} ({ctx.Runtime.ConfigLocation.Source})");
                ctx.Renderer.WriteLine($"  user config : {ConfigLocator.UserConfigPath}");
                ctx.Renderer.WriteLine($"  working dir : {ctx.Runtime.WorkingDirectory}");
                ctx.Renderer.WriteLine($"  history     : {_history.FilePath}");
                ctx.Renderer.WriteLine($"  sessions    : {ctx.Runtime.Store.DirectoryPath}");
                ctx.Renderer.WriteLine($"  undo depth  : {ctx.Runtime.Snapshots.UndoDepth} turn(s)");
                ctx.Renderer.WriteLine();

                var rows = ctx.Runtime.Credentials.Reports
                    .Select(r => new[]
                    {
                        r.ProviderId,
                        DescribeKeySource(r),
                        ctx.Runtime.Config.Providers.TryGetValue(r.ProviderId, out var p) ? p.Models.Count.ToString() : "0",
                    })
                    .ToList<IReadOnlyList<string>>();

                ctx.Renderer.Table("Providers", ["Provider", "API key source", "Models"], rows);
                return Task.FromResult(CommandOutcome.Continue);
            }));

        registry.Register(new Command(
            "exit", ["quit", "q", "bye"],
            "Exit Altlas",
            "",
            ctx =>
            {
                ctx.Renderer.WriteLine();
                return Task.FromResult(CommandOutcome.Exit);
            }));

        return registry;
    }

    private void PrintHelp()
    {
        var rows = _commands.Commands
            .Select(c => new[]
            {
                "/" + c.Name,
                c.Usage,
                c.Summary,
            })
            .ToList<IReadOnlyList<string>>();

        _renderer.Table("Commands (also usable without the slash)", ["Command", "Arguments", "Description"], rows);

        _renderer.WriteLine();
        _renderer.WriteLine("  Tab completes commands and model references.");
        _renderer.WriteLine("  Up/Down arrow recalls history. Ctrl+C interrupts a running turn.");
        _renderer.WriteLine("  A trailing backslash continues the line for multi-line prompts.");
        _renderer.WriteLine("  Anything that is not a command is sent to the model.");
    }

    private void PrintModels(CommandContext ctx)
    {
        var rows = new List<IReadOnlyList<string>>();

        foreach (var (providerId, provider) in ctx.Runtime.Config.Providers)
        {
            foreach (var model in provider.Models)
            {
                rows.Add(new[]
                {
                    $"{providerId}:{model.Id}",
                    model.DisplayName,
                    model.Reasoning ? "yes" : "no",
                    model.ThinkingEffort ?? "-",
                    $"{model.EffectiveMaxContextTokens:N0}",
                    providerId == ctx.Runtime.ProviderId && model.Id == ctx.Runtime.Model.Id ? "active" : "",
                });
            }
        }

        ctx.Renderer.Table("Models", ["Reference", "Name", "Reasoning", "Thinking", "Context", ""], rows);

        ctx.Renderer.WriteLine();
        foreach (var report in ctx.Runtime.Credentials.Reports)
            ctx.Renderer.WriteLine($"  {report.ProviderId,-12} key: {DescribeKeySource(report)}");

        var missing = ctx.Runtime.Credentials.MissingProviders.ToList();
        if (missing.Count > 0)
            ctx.Renderer.Warn($"No API key for: {string.Join(", ", missing)}");
    }

    private void PrintSessions(CommandContext ctx)
    {
        var sessions = ctx.Runtime.Store.List();
        if (sessions.Count == 0)
        {
            ctx.Renderer.Info($"No saved sessions in {ctx.Runtime.Store.DirectoryPath}");
            return;
        }

        var rows = sessions
            .Select(s => new[]
            {
                s.Id,
                s.UpdatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                s.MessageCount.ToString(),
                s.Title,
            })
            .ToList<IReadOnlyList<string>>();

        ctx.Renderer.Table("Saved sessions", ["Id", "Updated", "Messages", "First prompt"], rows);
    }

    private static string DescribeKeySource(CredentialReport report) => report.Source switch
    {
        ApiKeySource.Environment => $"env:${report.VariableName}",
        ApiKeySource.UserAuth => "~/.altlas/auth.json",
        ApiKeySource.AppSettings => "appsettings.json",
        _ => "(none)",
    };

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "...";

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _turnCts?.Dispose();
    }
}