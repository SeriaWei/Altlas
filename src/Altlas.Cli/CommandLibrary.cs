using System.Text;
using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Core.Subagents;
using Altlas.Tools;
using Altlas.Ui;

namespace Altlas.Cli;

/// <summary>
/// Builds the REPL command registry. Extracted from Repl to keep the REPL loop focused
/// on reading input and dispatching, not on defining every command's behavior.
/// </summary>
public static class CommandLibrary
{
    /// <summary>
    /// Registers all REPL commands into the given registry.
    /// </summary>
    public static CommandRegistry Build(AgentRuntime runtime, HistoryStore history)
    {
        var registry = new CommandRegistry();

        registry.Register(new Command(
            "help", ["?", "commands"],
            "Show available commands",
            "",
            ctx => { PrintHelp(ctx.Renderer, registry); return Task.FromResult(CommandOutcome.Continue); },
            word => registry.Names.Where(n => n.StartsWith(word, StringComparison.OrdinalIgnoreCase))));

        registry.Register(new Command(
            "clear", ["reset", "new"],
            "Clear the conversation",
            "[save]",
            ctx =>
            {
                // Save first so the conversation is not lost: the previous session
                // becomes resumable via /resume <id> before the new one starts.
                var savedId = ctx.Runtime.NewSession(saveCurrent: true);
                ctx.Renderer.Success(savedId is null
                    ? "Session cleared."
                    : $"Session cleared. Previous conversation saved as {savedId} (resume with /resume {savedId}).");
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

                ctx.Renderer.Success($"Switched to {runtime.ModelRef} ({runtime.Model.DisplayName})");
                ctx.Renderer.Info($"Thinking effort: {runtime.ThinkingEffort ?? "off"} · context {runtime.Model.EffectiveMaxContextTokens:N0} tokens");

                if (ctx.Runtime.LastConfigWriteError is { } writeError)
                    ctx.Renderer.Warn(writeError);

                return Task.FromResult(CommandOutcome.Continue);
            },
            word => runtime.Config.GetAllModelRefs()
                .Where(r => r.Contains(word, StringComparison.OrdinalIgnoreCase))));

        registry.Register(new Command(
            "thinking", ["think", "t"],
            "Show or set the reasoning effort",
            "[level]",
            ctx =>
            {
                if (ctx.Arguments.Count == 0)
                {
                    ctx.Renderer.Info($"Thinking effort: {runtime.ThinkingEffort ?? "off"}");
                    ctx.Renderer.Info($"Supported: {string.Join(", ", runtime.Model.ThinkingEffortChoices)}");
                    return Task.FromResult(CommandOutcome.Continue);
                }

                var level = ctx.Arguments[0].ToLowerInvariant();
                if (!runtime.TrySetThinking(level, out var thinkingError))
                {
                    ctx.Renderer.Error(thinkingError ?? $"Invalid level '{level}'.");
                    return Task.FromResult(CommandOutcome.Continue);
                }

                ctx.Renderer.Success($"Thinking effort: {runtime.ThinkingEffort ?? "off"}");

                if (ctx.Runtime.LastConfigWriteError is { } writeError)
                    ctx.Renderer.Warn(writeError);

                return Task.FromResult(CommandOutcome.Continue);
            },
            word => runtime.Model.ThinkingEffortChoices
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
            "subagents", ["sub", "sa"],
            "List background subagent tasks",
            "",
            ctx =>
            {
                var tasks = ctx.Runtime.Subagents.List();
                if (tasks.Count == 0)
                {
                    ctx.Renderer.Info("No background subagent tasks.");
                    return Task.FromResult(CommandOutcome.Continue);
                }

                var rows = tasks
                    .Select(t => new[]
                    {
                        t.Id,
                        t.State.ToString(),
                        t.Definition.Name,
                        $"{t.Elapsed.TotalSeconds:0.#}s",
                        $"{t.TurnsUsed}",
                        t.State is SubagentState.Queued or SubagentState.Running
                            ? Truncate(t.Activity?.Replace("\n", " ") ?? "-", 30)
                            : "-",
                        Truncate(t.TaskDescription.Replace("\n", " "), 40),
                    })
                    .ToList<IReadOnlyList<string>>();

                ctx.Renderer.Table(
                    "Background subagent tasks (use /subagent <id> for detail, send, tail, resume)",
                    ["ID", "State", "Agent", "Elapsed", "Turns", "Now", "Task"],
                    rows);
                return Task.FromResult(CommandOutcome.Continue);
            }));

        registry.Register(new Command(
            "subagent", [],
            "Inspect, steer, follow, cancel, or resume one subagent task",
            "<id> [status|send <msg>|tail|cancel|resume <instructions>]",
            ctx => DispatchSubagentAsync(ctx),
            word => runtime.Subagents.List()
                .Select(t => t.Id)
                .Where(id => id.StartsWith(word, StringComparison.OrdinalIgnoreCase))));

        registry.Register(new Command(
            "commands", ["cmds", "bg"],
            "List background commands",
            "",
            ctx =>
            {
                var all = ctx.Runtime.Background.All;
                if (all.Count == 0)
                {
                    ctx.Renderer.Info("No background commands.");
                    return Task.FromResult(CommandOutcome.Continue);
                }

                var rows = all
                    .Select(c => new[]
                    {
                        c.Id,
                        DescribeCommandState(c),
                        $"{c.ElapsedSeconds:0.#}s",
                        Truncate(c.Command.Replace("\n", " "), 60),
                    })
                    .ToList<IReadOnlyList<string>>();

                ctx.Renderer.Table("Background commands", ["ID", "State", "Elapsed", "Command"], rows);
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
                    new[] { "Messages sent", session.CompressedHistory.Count.ToString(), $"{session.OriginalHistory.Count} stored" },
                    new[] { "Compacted through", session.CompactionThrough.ToString(), "checkpoint" },
                    new[] { "Estimated tokens", $"{session.EstimatedTokens:N0}", $"{session.MaxContextTokens:N0}" },
                    new[] { "Usage", $"{session.UsageRatio * 100:0.#}%", $"{session.CompressionThreshold * 100:0.#}% threshold" },
                    new[] { "Compressions", session.CompressionCount.ToString(), session.IsCompressed ? "summary active" : "none" },
                };

                ctx.Renderer.Table("Context (compressed view / total)", ["", "Value", "Limit"], rows);
                return Task.FromResult(CommandOutcome.Continue);
            }));

        registry.Register(new Command(
            "compact", ["compress"],
            "Compress the conversation now",
            "[focus]",
            async ctx =>
            {
                var session = ctx.Runtime.Session;
                if (session.CompressedHistory.Count == 0)
                {
                    ctx.Renderer.Info("Nothing to compact.");
                    return CommandOutcome.Continue;
                }

                var focus = ctx.Arguments.Count == 0 ? null : string.Join(' ', ctx.Arguments);
                ctx.Renderer.Info(focus is null ? "Compacting..." : $"Compacting (focus: {focus})...");

                var report = await session.CompressAsync(ctx.Runtime.CompactionChatClient, focus);
                if (!report.Performed)
                {
                    ctx.Renderer.Info("Nothing to compact yet; the current tail already covers the conversation.");
                    return CommandOutcome.Continue;
                }

                ctx.Renderer.Success(
                    $"Compacted {report.MessagesBefore} -> {report.MessagesAfter} messages, " +
                    $"~{report.TokensBefore:N0} -> ~{report.TokensAfter:N0} tokens (saved ~{report.TokensSaved:N0})");

                // The checkpoint is part of the session, so write it now instead of
                // waiting for the next agent turn.
                PersistSession(ctx);
                return CommandOutcome.Continue;
            }));

        registry.Register(new Command(
            "tools", ["tool"],
            "List the tools available to the agent",
            "",
            ctx =>
            {
                // Discovery only adds tools. Read the tool list first so the metadata
                // also covers every tool if another server finishes between reads.
                var loading = ctx.Runtime.IsMcpLoading;
                var tools = ctx.Runtime.Tools;
                var mcpTools = ctx.Runtime.McpTools.ToDictionary(
                    tool => tool.ToolName, StringComparer.OrdinalIgnoreCase);
                var rows = tools
                    .Select(tool => new[]
                    {
                        tool.Name,
                        mcpTools.TryGetValue(tool.Name, out var mcpTool)
                            ? $"MCP ({mcpTool.ServerName})"
                            : "Built-in",
                        ToolPolicy.IsMutating(tool.Name) ? "yes" : "no",
                        Truncate(tool.Description, 60),
                    })
                    .ToList<IReadOnlyList<string>>();

                ctx.Renderer.Table("Tools", ["Tool", "Source", "Modifies files", "Description"], rows);
                if (loading)
                    ctx.Renderer.Info("MCP tools are still loading. Run /tools again to refresh the list.");
                return Task.FromResult(CommandOutcome.Continue);
            }));

        registry.Register(new Command(
            "todo", ["todos", "plan"],
            "Show the todo list, or edit it without the model",
            "[done <id>|start <id>|add <text>|clear]",
            ctx => RunTodoAsync(ctx),
            word => runtime.Session.Todos.Snapshot.Items
                .Select(item => item.Id)
                .Where(id => id.StartsWith(word, StringComparison.Ordinal))));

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

                var resumed = ctx.Runtime.Session;
                ctx.Renderer.Success(
                    $"Resumed session {id}: {resumed.OriginalHistory.Count} message(s), " +
                    $"~{resumed.EstimatedTokens:N0} tokens" +
                    (resumed.IsCompressed ? ", summary active" : ""));
                ctx.Renderer.Info($"Working directory: {ctx.Runtime.WorkingDirectory}");
                ctx.Renderer.RenderSession(ctx.Runtime.Session);
                return Task.FromResult(CommandOutcome.Continue);
            },
            word => runtime.Store.List().Select(s => s.Id)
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
            "cwd", ["cd", "directory"],
            "Show or switch the working directory",
            "[path]",
            ctx =>
            {
                if (ctx.Arguments.Count == 0)
                {
                    ctx.Renderer.WriteLine($"  working dir : {ctx.Runtime.WorkingDirectory}");
                    ctx.Renderer.WriteLine($"  base dir    : {ctx.Runtime.BaseWorkspace}");
                    return Task.FromResult(CommandOutcome.Continue);
                }

                var target = string.Join(' ', ctx.Arguments);
                if (!ctx.Runtime.TrySwitchWorkingDirectory(target, out var error))
                {
                    ctx.Renderer.Error(error ?? $"Could not switch to '{target}'.");
                    return Task.FromResult(CommandOutcome.Continue);
                }

                ctx.Renderer.Success($"Working directory: {ctx.Runtime.WorkingDirectory}");
                if (!ctx.Runtime.Workspace.IsWithinBase(ctx.Runtime.WorkingDirectory))
                    ctx.Renderer.Info("(outside the base workspace - sessions still save under the base)");

                return Task.FromResult(CommandOutcome.Continue);
            },
            word => Array.Empty<string>()));

        registry.Register(new Command(
            "config", ["settings"],
            "Show the active configuration",
            "",
            ctx =>
            {
                ctx.Renderer.Rule("Configuration");
                ctx.Renderer.WriteLine($"  config file : {ctx.Runtime.ConfigLocation.Path} ({ctx.Runtime.ConfigLocation.Source})");
                ctx.Renderer.WriteLine($"  user config : {ConfigLocator.UserConfigPath}");
                ctx.Renderer.WriteLine($"  user MCP    : {McpConfigLocator.UserMcpConfigPath}");
                ctx.Renderer.WriteLine($"  project MCP : {Path.Combine(ctx.Runtime.Workspace.BaseWorkspace, ".mcp.json")}");
                ctx.Renderer.WriteLine($"  working dir : {ctx.Runtime.WorkingDirectory}");
                ctx.Renderer.WriteLine($"  history     : {history.FilePath}");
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

    /// <summary>
    /// Handles /todo: with no arguments it prints the plan; otherwise it edits the list
    /// the same way the model's tools do, so a user can fix a plan without a turn.
    /// </summary>
    private static Task<CommandOutcome> RunTodoAsync(CommandContext ctx)
    {
        var list = ctx.Runtime.Todos;

        if (ctx.Arguments.Count == 0)
        {
            PrintTodos(ctx, list.Snapshot);
            return Task.FromResult(CommandOutcome.Continue);
        }

        var action = ctx.Arguments[0].ToLowerInvariant();
        var payload = ctx.Arguments.Count > 1 ? string.Join(' ', ctx.Arguments.Skip(1)) : string.Empty;

        switch (action)
        {
            case "done":
            case "complete":
                UpdateTodo(ctx, list, payload, TodoStatus.Completed, "Marked {0} completed.");
                return Task.FromResult(CommandOutcome.Continue);

            case "start":
            case "doing":
                UpdateTodo(ctx, list, payload, TodoStatus.InProgress, "{0} is now in progress.");
                return Task.FromResult(CommandOutcome.Continue);

            case "reset":
            case "pending":
                UpdateTodo(ctx, list, payload, TodoStatus.Pending, "{0} is back in the queue.");
                return Task.FromResult(CommandOutcome.Continue);

            case "add":
            {
                if (string.IsNullOrWhiteSpace(payload))
                {
                    ctx.Renderer.Error("Usage: /todo add <task>");
                    return Task.FromResult(CommandOutcome.Continue);
                }

                var result = list.Add([new TodoInput(payload)]);
                if (result.Added.Count == 0)
                {
                    ctx.Renderer.Error($"No todo was added: {string.Join("; ", result.Skipped)}.");
                    return Task.FromResult(CommandOutcome.Continue);
                }

                ctx.Renderer.Success($"Added {result.Added[0].Id}. {result.Added[0].Content}");
                PrintTodos(ctx, result.Snapshot);
                return Task.FromResult(CommandOutcome.Continue);
            }

            case "remove":
            case "rm":
            case "delete":
            {
                if (!list.TryRemove(payload, out var removed, out var error))
                {
                    ctx.Renderer.Error(error ?? "Nothing was removed.");
                    return Task.FromResult(CommandOutcome.Continue);
                }

                ctx.Renderer.Success($"Removed {removed.Id}. {removed.Content}");
                PrintTodos(ctx, list.Snapshot);
                return Task.FromResult(CommandOutcome.Continue);
            }

            case "clear":
            case "reset-all":
            {
                var before = list.Snapshot.Total;
                list.Clear();
                ctx.Renderer.Success(before == 0
                    ? "The todo list was already empty."
                    : $"Cleared {before} todo(s).");
                return Task.FromResult(CommandOutcome.Continue);
            }

            default:
                ctx.Renderer.Error($"Unknown action '{action}'. Use done, start, reset, add, remove, or clear.");
                return Task.FromResult(CommandOutcome.Continue);
        }
    }

    /// <summary>Applies a status change requested on the command line.</summary>
    private static void UpdateTodo(
        CommandContext ctx,
        TodoList list,
        string idOrContent,
        TodoStatus status,
        string message)
    {
        if (string.IsNullOrWhiteSpace(idOrContent))
        {
            ctx.Renderer.Error("Usage: /todo <done|start|reset> <id or exact task text>");
            return;
        }

        if (!list.TryUpdate(idOrContent, status, content: null, activeForm: null, out var updated, out var error))
        {
            ctx.Renderer.Error(error ?? "The todo could not be updated.");
            return;
        }

        ctx.Renderer.Success(string.Format(message, $"{updated.Id}. {updated.Content}"));
        PrintTodos(ctx, list.Snapshot);
    }

    /// <summary>Prints the plan as a table; a finished plan says so explicitly.</summary>
    private static void PrintTodos(CommandContext ctx, TodoSnapshot snapshot)
    {
        if (snapshot.IsEmpty)
        {
            ctx.Renderer.Info("The todo list is empty. The model fills it with TodoWrite when a task needs a plan.");
            return;
        }

        var rows = snapshot.Items
            .Select(item => new[]
            {
                item.Id,
                item.Status switch
                {
                    TodoStatus.Completed => "completed",
                    TodoStatus.InProgress => "in progress",
                    _ => "pending",
                },
                item.Content,
            })
            .ToList<IReadOnlyList<string>>();

        var title = snapshot.AllCompleted
            ? $"Todo list ({TodoDisplay.Summary(snapshot)}) - all done"
            : $"Todo list ({TodoDisplay.Summary(snapshot)})";

        ctx.Renderer.Table(title, ["Id", "Status", "Task"], rows);

        if (!snapshot.AllCompleted && snapshot.Current is { } current)
            ctx.Renderer.WriteLine($"  Next: {current.Id}. {current.Content}");
    }

    private static void PrintHelp(IRenderer renderer, CommandRegistry registry)
    {
        var rows = registry.Commands
            .Select(c => new[]
            {
                "/" + c.Name,
                c.Usage,
                c.Summary,
            })
            .ToList<IReadOnlyList<string>>();

        renderer.Table("Commands (also usable without the slash)", ["Command", "Arguments", "Description"], rows);

        renderer.WriteLine();
        renderer.WriteLine("  Tab completes commands and model references.");
        renderer.WriteLine("  Up/Down arrow recalls history. ESC interrupts a running turn; Ctrl+C exits.");
        renderer.WriteLine("  Ctrl+P cycles to the next model (wraps around).");
        renderer.WriteLine("  A trailing backslash continues the line for multi-line prompts.");
        renderer.WriteLine("  Anything that is not a command is sent to the model.");
    }

    private static void PrintModels(CommandContext ctx)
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
                    string.Join(",", model.ThinkingEfforts),
                    $"{model.EffectiveMaxContextTokens:N0}",
                    providerId == ctx.Runtime.Models.ProviderId && model.Id == ctx.Runtime.Model.Id ? "active" : "",
                });
            }
        }

        ctx.Renderer.Table("Models", ["Reference", "Name", "Reasoning", "Thinking", "Supported efforts", "Context", ""], rows);

        ctx.Renderer.WriteLine();
        foreach (var report in ctx.Runtime.Credentials.Reports)
            ctx.Renderer.WriteLine($"  {report.ProviderId,-12} key: {DescribeKeySource(report)}");

        var missing = ctx.Runtime.Credentials.MissingProviders.ToList();
        if (missing.Count > 0)
            ctx.Renderer.Warn($"No API key for: {string.Join(", ", missing)}");
    }

    private static void PrintSessions(CommandContext ctx)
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
                s.IsCompacted ? "yes" : "",
                s.Title,
            })
            .ToList<IReadOnlyList<string>>();

        ctx.Renderer.Table("Saved sessions", ["Id", "Updated", "Messages", "Compacted", "First prompt"], rows);
    }

    /// <summary>Persists the session after a command that mutates persisted state.</summary>
    private static void PersistSession(CommandContext ctx)
    {
        try
        {
            ctx.Runtime.SaveSession();
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.UnauthorizedAccessException)
        {
            ctx.Renderer.Warn($"Could not save the session: {ex.Message}");
        }
    }

    private static string DescribeKeySource(CredentialReport report) => report.Source switch
    {
        ApiKeySource.Environment => $"env:${report.VariableName}",
        ApiKeySource.UserAuth => "~/.altlas/auth.json",
        ApiKeySource.AppSettings => "appsettings.json",
        _ => "(none)",
    };

    private static string DescribeCommandState(BackgroundCommand command) => command.State switch
    {
        BackgroundCommandState.Running => "running",
        BackgroundCommandState.Killed => "killed",
        _ => $"exit {command.ExitCode}",
    };

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "...";

    // ------------------------------------------------------------- subagent detail

    /// <summary>
    /// Handles /subagent: status (default), send a steering message, tail the live
    /// transcript, cancel, or resume a finished task with its history.
    /// </summary>
    private static async Task<CommandOutcome> DispatchSubagentAsync(CommandContext ctx)
    {
        if (ctx.Arguments.Count == 0)
        {
            ctx.Renderer.Info("Usage: /subagent <id> [status|send <msg>|tail|cancel|resume <instructions>]");
            return CommandOutcome.Continue;
        }

        var id = ctx.Arguments[0];
        var task = ctx.Runtime.Subagents.Get(id);
        if (task is null)
        {
            ctx.Renderer.Error($"Subagent task '{id}' not found. Use /subagents to list tasks.");
            return CommandOutcome.Continue;
        }

        var action = ctx.Arguments.Count > 1 ? ctx.Arguments[1].ToLowerInvariant() : "status";
        var payload = ctx.Arguments.Count > 2
            ? string.Join(' ', ctx.Arguments.Skip(2))
            : string.Empty;

        switch (action)
        {
            case "status":
                PrintTaskStatus(ctx, task);
                return CommandOutcome.Continue;

            case "send":
                if (string.IsNullOrWhiteSpace(payload))
                {
                    ctx.Renderer.Error("Usage: /subagent <id> send <message>");
                    return CommandOutcome.Continue;
                }

                if (task.IsTerminal)
                {
                    ctx.Renderer.Error($"Task '{id}' already {task.State}; use resume to continue it with history.");
                    return CommandOutcome.Continue;
                }

                if (task.EnqueueSteering(payload))
                    ctx.Renderer.Success($"Queued for {id}; delivered after its current turn.");
                else
                    ctx.Renderer.Error($"Could not queue the message for '{id}' (it is finishing up or the inbox is full).");
                return CommandOutcome.Continue;

            case "tail":
                await TailTaskAsync(ctx, task);
                return CommandOutcome.Continue;

            case "cancel":
                ctx.Renderer.Info(task.Cancel()
                    ? $"Cancellation requested for {id}."
                    : $"Task '{id}' not found or already finished.");
                return CommandOutcome.Continue;

            case "resume":
                if (!task.IsTerminal)
                {
                    ctx.Renderer.Error($"Task '{id}' is still {task.State}; wait for it to finish before resuming.");
                    return CommandOutcome.Continue;
                }

                if (string.IsNullOrWhiteSpace(payload))
                {
                    ctx.Renderer.Error("Usage: /subagent <id> resume <instructions>");
                    return CommandOutcome.Continue;
                }

                try
                {
                    var newId = ctx.Runtime.Subagents.Resume(id, payload);
                    ctx.Renderer.Success($"Resumed as {newId}; continuing from {id}'s history.");
                }
                catch (InvalidOperationException ex)
                {
                    ctx.Renderer.Error(ex.Message);
                }

                return CommandOutcome.Continue;

            default:
                ctx.Renderer.Error($"Unknown action '{action}'. Use status, send, tail, cancel, or resume.");
                return CommandOutcome.Continue;
        }
    }

    /// <summary>Prints a task's state, activity, and its most recent transcript entries.</summary>
    private static void PrintTaskStatus(CommandContext ctx, SubagentTask task)
    {
        ctx.Renderer.Rule($"Subagent {task.Id}");
        ctx.Renderer.WriteLine($"  agent    : {task.Definition.Name}");
        ctx.Renderer.WriteLine($"  state    : {task.State}");
        ctx.Renderer.WriteLine($"  elapsed  : {task.Elapsed.TotalSeconds:0.#}s");
        ctx.Renderer.WriteLine($"  turns    : {task.TurnsUsed}/{(task.Definition.MaxTurns > 0 ? task.Definition.MaxTurns.ToString() : "\u221e")}");

        if (task.Activity is { } activity)
            ctx.Renderer.WriteLine($"  now      : {activity}");

        if (task.QueuedSteeringCount > 0)
            ctx.Renderer.WriteLine($"  queued   : {task.QueuedSteeringCount} follow-up message(s)");

        if (task.State == SubagentState.Failed && task.Error is { } error)
            ctx.Renderer.WriteLine($"  error    : {error}");

        ctx.Renderer.WriteLine($"  task     : {Truncate(task.TaskDescription.Replace("\n", " "), 100)}");

        if (task.State == SubagentState.Completed && task.Result is { } result)
        {
            ctx.Renderer.WriteLine();
            ctx.Renderer.WriteLine($"  result ({result.Turns} turn(s), {result.ToolCalls} tool call(s)):");
            foreach (var line in result.Result.Split('\n'))
                ctx.Renderer.WriteLine("    " + line);
        }

        task.FlushTranscript();
        var transcript = task.Transcript;
        if (transcript.Count > 0)
        {
            ctx.Renderer.WriteLine();
            ctx.Renderer.WriteLine($"  recent transcript (last {Math.Min(transcript.Count, 12)} of {transcript.Count}):");
            foreach (var entry in transcript.Skip(Math.Max(0, transcript.Count - 12)))
                ctx.Renderer.WriteLine("    " + FormatTranscriptEntry(entry));
        }
    }

    /// <summary>
    /// Follows a task's transcript live until it finishes, the user exits (Ctrl+C),
    /// or a safety deadline passes. Prints only new entries each poll so the output
    /// reads like a stream.
    /// </summary>
    private static async Task TailTaskAsync(CommandContext ctx, SubagentTask task)
    {
        ctx.Renderer.Info($"Following {task.Id} (Ctrl+C to exit)...\n");

        long printedThrough = 0; // absolute index of the first entry not yet printed
        var deadline = DateTime.UtcNow.AddMinutes(10);

        while (!task.IsTerminal && DateTime.UtcNow < deadline)
        {
            await Task.Delay(400);

            if (ctx.CancelRequested())
            {
                ctx.Renderer.Warn("Stopped following.");
                return;
            }

            PrintNewTranscriptEntries(ctx, task, ref printedThrough);
        }

        PrintNewTranscriptEntries(ctx, task, ref printedThrough);

        ctx.Renderer.WriteLine();
        ctx.Renderer.Info($"Task {task.Id} reached {task.State}." +
            (task.IsTerminal ? "" : " (follow deadline reached)"));
    }

    /// <summary>
    /// Prints transcript entries the caller has not seen yet. Tracks an absolute index so
    /// entries dropped from the front of the capped transcript do not shift the cursor.
    /// </summary>
    private static void PrintNewTranscriptEntries(
        CommandContext ctx,
        SubagentTask task,
        ref long printedThrough)
    {
        task.FlushTranscript();
        var snapshot = task.TranscriptSnapshot;

        for (var i = 0; i < snapshot.Entries.Count; i++)
        {
            var absoluteIndex = snapshot.StartIndex + i;
            if (absoluteIndex < printedThrough)
                continue;

            ctx.Renderer.WriteLine(FormatTranscriptEntry(snapshot.Entries[i]));
            printedThrough = absoluteIndex + 1;
        }
    }

    /// <summary>Renders one transcript entry as a compact, prefixed console line.</summary>
    private static string FormatTranscriptEntry(TranscriptEvent entry)
    {
        var text = Truncate(entry.Text.Replace("\n", " "), 160);
        return entry.Kind switch
        {
            TranscriptEventKind.User => $"[user] {text}",
            TranscriptEventKind.Assistant => $"[assistant] {text}",
            TranscriptEventKind.Thinking => $"[thinking] {text}",
            TranscriptEventKind.System => $"[system] {text}",
            TranscriptEventKind.ToolCall => $"[tool\u2192 {entry.ToolName}] {text}",
            TranscriptEventKind.ToolResult => $"[tool\u2190 {entry.ToolName}] {text}",
            _ => text,
        };
    }
}
