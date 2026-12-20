using System.Collections.Concurrent;
using System.Text;
using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Core.Logging;
using Altlas.Core.Subagents;
using Altlas.Tools;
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
    private volatile bool _exitRequested;
    private string? _lastStatusKey;
    private bool _disposed;
    private Task? _escapeMonitorTask;
    private CancellationTokenSource? _escapeMonitorCts;

    // Background subagent notification plumbing. Completions and mid-run help requests
    // are queued by the manager's events (fired on worker threads) and drained on the
    // main loop thread, so nothing is printed from a non-main thread and the editor can
    // be woken.
    private readonly ConcurrentQueue<PendingSubagentEvent> _pendingNotifications = new();
    private volatile bool _wakeRequested;

    /// <summary>A queued subagent notification: a finished task or a mid-run help request.</summary>
    private readonly record struct PendingSubagentEvent(SubagentTask Task, bool IsHelp, string? HelpMessage);

    public Repl(IRenderer renderer, AgentRuntime runtime, LineEditor editor, HistoryStore history)
    {
        _renderer = renderer;
        _runtime = runtime;
        _history = history;
        _editor = editor;
        _editor.CancelRequested = () => _cancelRequested;
        _editor.WakeRequested = () => _wakeRequested;

        // Single delivery path: queue every completion and wake the editor so the idle
        // REPL notices promptly instead of waiting for the next keypress. No printing
        // happens here - the worker thread must never touch the renderer; the drain loop
        // on the main thread does all rendering and session mutation.
        runtime.Subagents.TaskCompleted += OnSubagentCompleted;
        runtime.Subagents.TaskNotified += OnSubagentNotified;

        runtime.SetCallbacks(
            onThinking: chunk => _renderer.ThinkingChunk(chunk),
            onText: chunk => _renderer.AnswerChunk(chunk),
            onCompression: report =>
            {
                if (report.Performed)
                {
                    _renderer.Info(
                        $"Compacted history: {report.MessagesBefore} -> {report.MessagesAfter} messages, " +
                        $"~{report.TokensBefore:N0} -> ~{report.TokensAfter:N0} tokens");
                }
            });

        _commands = CommandLibrary.Build(runtime, history);

        // Live indicator at the prompt: how many background subagents and commands are
        // still running. The editor repaints the row several times a second, so the
        // suffix (and the elapsed time it carries) updates on its own.
        _editor.StatusProvider = BuildRunningSuffix;

        // Ctrl+P cycles through the configured models without leaving the prompt.
        _editor.CycleModelRequested = CycleModel;

        Log.Info("repl",
            $"REPL ready | model {_runtime.ModelRef}, working directory '{_runtime.WorkingDirectory}'");
    }

    /// <summary>Prints the welcome banner.</summary>
    public void ShowBanner()
    {
        _renderer.Banner(new BannerInfo(
            Title: "Altlas Agent",
            Version: Version,
            Model: _runtime.Model.DisplayName,
            ModelRef: _runtime.ModelRef,
            Thinking: _runtime.ThinkingEffort ?? "off",
            WorkingDirectory: _runtime.WorkingDirectory,
            ConfigPath: _runtime.ConfigLocation.Path));
    }

    /// <summary>Runs the read-eval-print loop until the user exits.</summary>
    public async Task<int> RunAsync()
    {
        Console.CancelKeyPress += OnCancelKeyPress;

        try
        {
            string? resumeDraft = null;

            while (true)
            {
                // A pending Ctrl+C exit wins over any queued notification work.
                if (_exitRequested)
                    break;

                // Clear any stale cancel flag (e.g. ESC interrupting the previous turn)
                // so the next Read waits for real input instead of returning instantly.
                _cancelRequested = false;

                // Surface any subagent completions that arrived since the last iteration.
                await DrainSubagentNotificationsAsync();
                MaybePrintStatus();

                var read = _editor.Read(_renderer.Theme.Prompt, complete: CompleteInput, initialText: resumeDraft);
                resumeDraft = null;

                if (read.Status == LineReadStatus.Eof)
                {
                    _renderer.WriteLine();
                    break;
                }

                if (read.Status == LineReadStatus.Cancelled)
                {
                    if (_exitRequested)
                        break;

                    _renderer.Warn("Cancelled. Type /exit to quit.");
                    continue;
                }

                // Woken by a background event: handle it, keep the half-typed line, and
                // resume waiting without discarding the user's draft.
                if (read.Status == LineReadStatus.Interrupted)
                {
                    resumeDraft = _editor.Draft;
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

    private async Task RunTurnAsync(string input, bool isNotification = false)
    {
        if (!isNotification)
            _runtime.Snapshots.BeginTurn();

        _turnCts = new CancellationTokenSource();

        _renderer.TurnStarted();

        // Start monitoring for ESC key during the turn
        StartEscapeMonitor(_turnCts.Token);

        try
        {
            var result = isNotification
                ? await _runtime.Engine.RunNotificationAsync(input, _turnCts.Token)
                : await _runtime.Engine.RunTurnAsync(input, _turnCts.Token);

            _renderer.ThinkingEnded();
            _renderer.AnswerEnded();
            _renderer.TurnEnded();

            if (result.Cancelled)
            {
                Log.Warning("repl", "The turn was cancelled by the user");
                _renderer.Warn("Turn cancelled.");
            }
            else if (result.Text.Length == 0 && result.ToolCalls == 0)
            {
                Log.Warning("repl", "The model returned an empty response with no tool calls");
                _renderer.Info("The model returned an empty response.");
            }
        }
        catch (OperationCanceledException)
        {
            _renderer.ThinkingEnded();
            _renderer.AnswerEnded();
            _renderer.TurnEnded();
            Log.Info("repl", "The turn was cancelled (ESC)");
            _renderer.Warn("Turn cancelled.");
        }
        catch (Exception ex)
        {
            _renderer.ThinkingEnded();
            _renderer.AnswerEnded();
            _renderer.TurnEnded();

            // The turn ended in an exception: this is the record of which prompt failed and
            // why, which is otherwise only visible as a red line that scrolls away.
            Log.Error("repl",
                $"The turn failed after \"{LogFormatter.OneLine(Truncate(input, 200))}\"",
                ex);

            _renderer.Error($"{ex.GetType().Name}: {ex.Message}");
            _renderer.Info("Run /config to inspect the active configuration, or /help for commands.");
        }
        finally
        {
            StopEscapeMonitor();
            _turnCts.Dispose();
            _turnCts = null;
            PersistSession();
        }
    }

    /// <summary>Truncates text for a log line.</summary>
    private static string Truncate(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text!.Length <= maxChars)
            return text ?? string.Empty;

        return string.Concat(text.AsSpan(0, maxChars), $"… (+{text.Length - maxChars} chars)");
    }

    /// <summary>
    /// Saves the session after every turn so a crash or kill never loses the conversation.
    /// Reuses the id from the first save; silent unless saving fails.
    /// </summary>
    private void PersistSession()
    {
        if (_runtime.Session.OriginalHistory.Count == 0)
            return;

        try
        {
            _runtime.SaveSession();
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.UnauthorizedAccessException)
        {
            Log.Error("repl", "The session could not be saved after the turn", ex);
            _renderer.Warn($"Could not save the session: {ex.Message}");
        }
    }

    /// <summary>
    /// Ctrl+C requests a clean exit - ESC is the way to interrupt a turn. The event is
    /// swallowed so shutdown stays orderly: any in-flight turn is cancelled, and the main
    /// loop notices <see cref="_exitRequested"/> and breaks out on its next pass.
    /// </summary>
    private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        _exitRequested = true;

        if (_turnCts is { } cts && !cts.IsCancellationRequested)
        {
            cts.Cancel();
            CancelAllSubagents();
        }

        // Wake the editor so an idle REPL notices the exit immediately.
        _cancelRequested = true;
    }

    /// <summary>
    /// Cancels all running and queued subagents.
    /// </summary>
    private void CancelAllSubagents()
    {
        var count = _runtime.Subagents.CancelAll();
        if (count > 0)
        {
            _renderer.Info($"Cancelled {count} background subagent{(count == 1 ? "" : "s")}.");
        }
    }

    /// <summary>
    /// Starts monitoring for ESC key press during a turn. When ESC is detected,
    /// cancels the current turn and all running subagents.
    /// </summary>
    private void StartEscapeMonitor(CancellationToken turnToken)
    {
        StopEscapeMonitor();

        // Capture the CTS locally: the field is cleared when the monitor stops, and a
        // running task that read the field would hit a NullReferenceException.
        var cts = CancellationTokenSource.CreateLinkedTokenSource(turnToken);
        _escapeMonitorCts = cts;

        _escapeMonitorTask = Task.Run(async () =>
        {
            try
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    // A command-approval prompt read by a running tool owns the keyboard;
                    // consuming its keys here would swallow the user's answer.
                    if (!_editor.IsReading && Console.KeyAvailable)
                    {
                        var key = Console.ReadKey(intercept: true);
                        if (key.Key == ConsoleKey.Escape)
                        {
                            if (_turnCts is { } turnCts && !turnCts.IsCancellationRequested)
                            {
                                Log.Info("repl", "ESC received; interrupting the running turn");
                                _cancelRequested = true;
                                turnCts.Cancel();
                                CancelAllSubagents();
                            }
                            return;
                        }
                    }
                    await Task.Delay(50, cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when turn completes or monitor is stopped
            }
            catch (Exception ex)
            {
                // Console.KeyAvailable throws when stdin is redirected (piped input,
                // CI). That is not fatal: the turn simply cannot be interrupted by ESC.
                Log.Debug("repl", $"The ESC monitor stopped: {ex.GetType().Name}: {ex.Message}");
                System.Diagnostics.Debug.WriteLine($"ESC monitor stopped: {ex.GetType().Name}: {ex.Message}");
            }
        }, cts.Token);
    }

    /// <summary>
    /// Stops the ESC key monitor without blocking. The CTS is disposed once the monitor
    /// task has actually finished, so the task can never observe a disposed token.
    /// </summary>
    private void StopEscapeMonitor()
    {
        var cts = _escapeMonitorCts;
        var task = _escapeMonitorTask;
        _escapeMonitorCts = null;
        _escapeMonitorTask = null;

        if (cts is null)
            return;

        cts.Cancel();

        if (task is null || task.IsCompleted)
        {
            cts.Dispose();
            return;
        }

        // Dispose only after the monitor has unwound, so a tick that already read
        // cts.Token cannot trip over a disposed source.
        _ = task.ContinueWith(_ => cts.Dispose(), TaskScheduler.Default);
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
            Log.Debug("repl", $"Unknown command '/{name}'");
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
            Log.Debug("repl", "/{0} {1}", command.Name, string.Join(' ', context.Arguments));
            return await command.Handler(context);
        }
        catch (OperationCanceledException)
        {
            Log.Info("repl", $"/{command.Name} was cancelled");
            _renderer.Warn("Cancelled.");
            return CommandOutcome.Continue;
        }
        catch (Exception ex)
        {
            // A command that throws is a bug in Altlas, not user error: log the stack.
            Log.Error("repl", $"/{command.Name} failed", ex);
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

    /// <summary>
    /// Cycles to the next configured model (Ctrl+P), wrapping back to the first after the
    /// last. Runs on the editor's read loop thread; the edit row is cleared before printing
    /// so the confirmation does not get glued onto the half-typed prompt.
    /// </summary>
    private void CycleModel()
    {
        var refs = _runtime.Config.GetAllModelRefs().ToList();
        if (refs.Count == 0)
        {
            _editor.Notice = "No models configured.";
            return;
        }

        var current = refs.FindIndex(r =>
            string.Equals(r, _runtime.ModelRef, StringComparison.OrdinalIgnoreCase));
        var next = refs[(current + 1) % refs.Count];

        if (!_runtime.TrySelectModel(next, out var error))
        {
            _editor.Notice = error ?? "Unknown model.";
            return;
        }

        var notice = $"Model: {_runtime.ModelRef} ({_runtime.Model.DisplayName})";
        if (_runtime.LastConfigWriteError is { } writeError)
            notice += $"  ({writeError})";

        _editor.Notice = notice;
    }

    private void MaybePrintStatus()
    {
        var session = _runtime.Session;

        // Background work counts toward the key so the line is reprinted when a task
        // starts or finishes even though model and context did not change. The todo
        // progress is part of it for the same reason.
        var runningSubs = _runtime.Subagents.List().Count(t => t.State is SubagentState.Queued or SubagentState.Running);
        var doneSubs = _runtime.Subagents.List().Count(t => t.State is not (SubagentState.Queued or SubagentState.Running));
        var runningCmds = _runtime.Background.Running.Count;
        var todos = session.Todos.Snapshot;

        var key = $"{_runtime.ModelRef}|{_runtime.ThinkingEffort}|{session.EstimatedTokens / 1000}|{session.IsCompressed}|{runningSubs}|{doneSubs}|{runningCmds}|{todos.Progress}|{todos.AllCompleted}";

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

        // The plan's progress belongs on the status line: it is what the turn is working on.
        if (TodoDisplay.Live(todos) is { } todoStatus)
            parts.Add($"todo:{todoStatus}");

        // Background subagent indicator: how many are still running.
        if (runningSubs > 0) parts.Add($"sub:{runningSubs} running");
        else if (doneSubs > 0) parts.Add($"sub:{doneSubs} done");

        // Background commands are polled by the model, but they still deserve a visible
        // indicator while they run.
        if (runningCmds > 0) parts.Add($"cmd:{runningCmds} running");

        var line = string.Join(_renderer.Theme.StatusSeparator, parts) + _renderer.Theme.StatusSeparator + _runtime.WorkingDirectory;
        _renderer.WriteLine(_renderer.Capabilities.Ansi ? Ansi.Gray(line) : line);
    }

    /// <summary>
    /// Live indicator appended to the prompt line: how many background subagents and
    /// commands are still running plus the longest elapsed time, and the todo progress
    /// with the task being worked on. The editor repaints the row several times a second,
    /// so it updates on its own.
    /// </summary>
    private string BuildRunningSuffix()
    {
        var runningSubs = _runtime.Subagents.List()
            .Where(t => t.State is SubagentState.Queued or SubagentState.Running)
            .ToList();
        var runningCmds = _runtime.Background.Running;
        var todos = TodoDisplay.Live(_runtime.Session.Todos.Snapshot);

        if (runningSubs.Count == 0 && runningCmds.Count == 0 && todos is null)
            return string.Empty;

        var parts = new List<string>(3);
        if (runningSubs.Count > 0) parts.Add($"sub:{runningSubs.Count}");
        if (runningCmds.Count > 0) parts.Add($"cmd:{runningCmds.Count}");

        var longest = LongestElapsed(runningSubs, runningCmds);
        if (longest is { } elapsed)
            parts.Add(FormatElapsed(elapsed));

        if (todos is not null)
            parts.Add($"todo {todos}");

        return $"{_renderer.Theme.BusyIcon}{string.Join(_renderer.Theme.StatusSeparator, parts)}";
    }

    private static TimeSpan? LongestElapsed(List<SubagentTask> subs, IReadOnlyList<BackgroundCommand> cmds)
    {
        TimeSpan? longest = null;

        foreach (var sub in subs)
            if (longest is null || sub.Elapsed > longest)
                longest = sub.Elapsed;

        foreach (var cmd in cmds)
        {
            var elapsed = TimeSpan.FromSeconds(cmd.ElapsedSeconds);
            if (longest is null || elapsed > longest)
                longest = elapsed;
        }

        return longest;
    }

    private static string FormatElapsed(TimeSpan elapsed) =>
        elapsed.TotalSeconds < 1
            ? $"{elapsed.TotalMilliseconds:0}ms"
            : elapsed.TotalSeconds < 60
                ? $"{elapsed.TotalSeconds:0.#}s"
                : $"{(int)elapsed.TotalMinutes}m{elapsed.Seconds:00}s";

    // ----------------------------------------------------------- subagent notifications

    /// <summary>
    /// Called on a worker thread when a background subagent finishes. It only queues the
    /// task and flags the editor to wake; all rendering and session mutation happens on
    /// the main loop thread in <see cref="DrainSubagentNotificationsAsync"/>.
    /// </summary>
    private void OnSubagentCompleted(SubagentTask task)
    {
        _pendingNotifications.Enqueue(new PendingSubagentEvent(task, IsHelp: false, null));
        _wakeRequested = true;
    }

    /// <summary>
    /// Called on a worker thread when a running subagent asks for help mid-run. Queued
    /// and drained like completions; the main agent is notified so it can reply.
    /// </summary>
    private void OnSubagentNotified(SubagentTask task, string message)
    {
        _pendingNotifications.Enqueue(new PendingSubagentEvent(task, IsHelp: true, message));
        _wakeRequested = true;
    }

    /// <summary>
    /// Drains queued subagent completions at a safe point (idle, between turns). Prints
    /// one line per task, then injects the combined result into the session and runs a
    /// turn so the main agent is actually notified and can act on it.
    /// </summary>
    private async Task DrainSubagentNotificationsAsync()
    {
        // Clear the wake flag first; anything arriving after this re-sets it and is
        // picked up on the next loop pass without losing a notification.
        _wakeRequested = false;

        if (_pendingNotifications.IsEmpty)
            return;

        var delivered = new List<PendingSubagentEvent>();
        while (_pendingNotifications.TryDequeue(out var pending))
            delivered.Add(pending);

        if (delivered.Count == 0)
            return;

        // The editor's row still shows the half-typed prompt; clear it so the
        // notification does not get glued onto it.
        _editor.ClearInputRow();

        var completions = delivered.Where(d => !d.IsHelp).Select(d => d.Task).ToList();
        var helps = delivered.Where(d => d.IsHelp).ToList();

        foreach (var task in completions)
            _renderer.Info(SubagentNotifications.FormatCompletionLine(task));

        foreach (var help in helps)
            _renderer.Info(SubagentNotifications.FormatHelpLine(help.Task, help.HelpMessage!));

        var sb = new StringBuilder();
        if (completions.Count > 0)
            sb.Append(SubagentNotifications.BuildMessage(completions));

        if (helps.Count > 0)
        {
            if (sb.Length > 0)
                sb.Append("\n\n");

            sb.Append(string.Join("\n\n", helps.Select(h =>
                SubagentNotifications.BuildHelpMessage(h.Task, h.HelpMessage!))));
        }

        await RunTurnAsync(sb.ToString(), isNotification: true);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Log.Info("repl", "REPL disposed");
        _runtime.Subagents.TaskCompleted -= OnSubagentCompleted;
        _runtime.Subagents.TaskNotified -= OnSubagentNotified;
        StopEscapeMonitor();
        _turnCts?.Dispose();
    }
}
