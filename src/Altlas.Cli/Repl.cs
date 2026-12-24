using System.Collections.Concurrent;
using System.Text;
using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Core.Logging;
using Altlas.Core.Subagents;
using Altlas.Tools;
using Altlas.Tui;
using Altlas.Ui;

namespace Altlas.Cli;

/// <summary>
/// The interactive loop: reads a line, dispatches commands, runs agent turns, and keeps
/// the user informed about state (model, thinking level, context usage) at all times.
/// Turns run in the background so the input box stays live while the model works; messages
/// submitted during a turn are queued and run as soon as the current turn finishes.
/// </summary>
public sealed class Repl : IDisposable
{
    private readonly IRenderer _renderer;
    private readonly IPrompt _input;
    private readonly InputBroker? _broker;
    private readonly AgentRuntime _runtime;
    private readonly CommandRegistry _commands;
    private readonly HistoryStore _history;

    private CancellationTokenSource? _turnCts;
    private Task<TurnResult>? _turnTask;
    private string? _currentTurnInput;
    private bool _currentTurnIsNotification;
    private readonly Queue<string> _queuedInputs = new();
    private volatile bool _cancelRequested;
    private volatile bool _exitRequested;
    private bool _disposed;

    // Advances the spinner glyph of the live status line; the prompt repaints several times a
    // second, so incrementing it on each status read animates the icon above the input box.
    private int _spinnerFrame;

    // Background subagent notification plumbing. Completions and mid-run help requests
    // are queued by the manager's events (fired on worker threads) and drained on the
    // main loop thread, so nothing is printed from a non-main thread and the prompt can
    // be woken.
    private readonly ConcurrentQueue<PendingSubagentEvent> _pendingNotifications = new();

    /// <summary>A queued subagent notification: a finished task or a mid-run help request.</summary>
    private readonly record struct PendingSubagentEvent(SubagentTask Task, bool IsHelp, string? HelpMessage);

    /// <param name="input">Line input: the inline TUI prompt, or a plain stdin reader.</param>
    /// <param name="broker">
    /// The TUI's prompt broker when the inline UI is active; null for plain input. Enables the
    /// live status, footer, model cycling, ESC-to-interrupt and background wake-ups.
    /// </param>
    public Repl(IRenderer renderer, AgentRuntime runtime, IPrompt input, HistoryStore history, InputBroker? broker = null)
    {
        _renderer = renderer;
        _runtime = runtime;
        _history = history;
        _input = input;
        _broker = broker;

        // Single delivery path: queue every completion and wake the prompt so the idle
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

        if (_broker is not null)
        {
            // Live indicator at the prompt: how many background subagents and commands are
            // still running. The prompt repaints several times a second, so the suffix (and
            // the elapsed time it carries) updates on its own.
            _broker.StatusProvider = BuildRunningSuffix;
            _broker.FooterProvider = BuildFooter;

            // Ctrl+P cycles through the configured models without leaving the prompt.
            _broker.CycleModelRequested = CycleModel;

            // ESC interrupts a running turn first; otherwise it cancels the edit line.
            _broker.EscapeRequested = TryInterruptTurn;
        }

        Log.Info("repl",
            $"REPL ready | model {_runtime.ModelRef}, working directory '{_runtime.WorkingDirectory}'");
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

                // Fold a finished background turn into the transcript before doing anything
                // else, so its status line and warnings land in order.
                if (_turnTask is { IsCompleted: true })
                    CompleteTurn();

                if (_turnTask is null)
                {
                    // Surface any subagent completions that arrived since the last iteration.
                    if (TryDrainSubagentNotifications(out var notification))
                    {
                        StartTurn(notification, isNotification: true);
                        continue;
                    }

                    // Run anything the user submitted while the previous turn was busy.
                    if (_queuedInputs.Count > 0)
                    {
                        var next = _queuedInputs.Dequeue();
                        _renderer.UserMessage(next);
                        var queuedOutcome = await HandleInputAsync(next);
                        if (queuedOutcome == CommandOutcome.Exit)
                            break;

                        continue;
                    }
                }

                var read = _input.Read(_renderer.Theme.Prompt, complete: CompleteInput, initialText: resumeDraft);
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
                    resumeDraft = read.Text;
                    continue;
                }

                var input = read.Text.Trim();
                if (input.Length == 0)
                    continue;

                _history.Add(input);

                // A message typed while the model is working goes into the queue; the
                // current turn is not interrupted, and the queue drains after it ends.
                if (_turnTask is not null)
                {
                    _queuedInputs.Enqueue(input);
                    continue;
                }

                _renderer.UserMessage(input);
                var outcome = await HandleInputAsync(input);
                if (outcome == CommandOutcome.Exit)
                    break;
            }
        }
        finally
        {
            Console.CancelKeyPress -= OnCancelKeyPress;
            CancelAndWaitForTurn();
        }

        return 0;
    }

    /// <summary>Handles one submitted line (a slash command, a bare command, or a prompt).</summary>
    private async Task<CommandOutcome> HandleInputAsync(string input)
    {
        if (input[0] == '/')
            return await DispatchAsync(input[1..]);

        var outcomeForBare = await TryRunBareCommandAsync(input);
        if (outcomeForBare is not null)
            return outcomeForBare.Value;

        StartTurn(input, isNotification: false);
        return CommandOutcome.Continue;
    }

    // ------------------------------------------------------------- turn handling

    private void StartTurn(string input, bool isNotification)
    {
        if (!isNotification)
            _runtime.Snapshots.BeginTurn();

        var cts = new CancellationTokenSource();
        _turnCts = cts;
        _currentTurnInput = input;
        _currentTurnIsNotification = isNotification;

        _renderer.TurnStarted();

        var token = cts.Token;
        _turnTask = Task.Run(async () =>
            isNotification
                ? await _runtime.Engine.RunNotificationAsync(input, token)
                : await _runtime.Engine.RunTurnAsync(input, token));

        _ = _turnTask.ContinueWith(
            _ => _broker?.Wake(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Completes a finished background turn on the main loop thread: renders its terminal
    /// state, reports cancellation/failure, persists the session and clears the active turn.
    /// </summary>
    private void CompleteTurn()
    {
        var task = _turnTask;
        if (task is null || !task.IsCompleted)
            return;

        _turnTask = null;
        var input = _currentTurnInput ?? string.Empty;
        _currentTurnInput = null;
        _currentTurnIsNotification = false;

        TurnResult? result = null;
        Exception? error = null;
        var cancelled = false;

        try
        {
            result = task.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            error = ex;
        }

        _renderer.ThinkingEnded();
        _renderer.AnswerEnded();
        _renderer.TurnEnded();

        if (result?.Cancelled == true || cancelled)
        {
            Log.Warning("repl", "The turn was cancelled by the user");
            _renderer.Warn("Turn cancelled.");
        }
        else if (error is not null)
        {
            // The turn ended in an exception: this is the record of which prompt failed and
            // why, which is otherwise only visible as a red line that scrolls away.
            Log.Error("repl",
                $"The turn failed after \"{LogFormatter.OneLine(Truncate(input, 200))}\"",
                error);

            _renderer.Error($"{error.GetType().Name}: {error.Message}");
            _renderer.Info("Run /config to inspect the active configuration, or /help for commands.");
        }
        else if (result is { Text.Length: 0, ToolCalls: 0 })
        {
            Log.Warning("repl", "The model returned an empty response with no tool calls");
            _renderer.Info("The model returned an empty response.");
        }
        else if (result is { Text.Length: 0 })
        {
            // Tools ran, then the model's final request produced no reply, so the turn ended silently.
            Log.Warning("repl", $"The turn ended after {result.ToolCalls} tool call(s) without a model reply");
            _renderer.Warn(
                $"The turn stopped after {result.ToolCalls} tool call(s) without a reply from the model. " +
                "Send a message (for example \"continue\") to resume.");
        }

        _turnCts?.Dispose();
        _turnCts = null;
        PersistSession();
    }

    /// <summary>
    /// ESC during a running turn cancels it and all subagents, keeping the semantics the
    /// separate ESC monitor used to have. Returns false when no turn is running so Escape
    /// cancels the edit line instead.
    /// </summary>
    private bool TryInterruptTurn()
    {
        if (_turnTask is not { IsCompleted: false } || _turnCts is not { } cts || cts.IsCancellationRequested)
            return false;

        Log.Info("repl", "ESC received; interrupting the running turn");
        cts.Cancel();
        CancelAllSubagents();
        return true;
    }

    private void CancelAndWaitForTurn()
    {
        try
        {
            if (_turnCts is { } cts && !cts.IsCancellationRequested)
            {
                cts.Cancel();
                CancelAllSubagents();
            }

            var task = _turnTask;
            if (task is not null)
            {
                try
                {
                    task.Wait(TimeSpan.FromSeconds(3));
                }
                catch (AggregateException)
                {
                    // The turn failed; the normal completion path has already logged it.
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug("repl", $"Shutdown while waiting for the turn: {ex.GetType().Name}: {ex.Message}");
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
        RequestExit();
    }

    /// <summary>
    /// Ends the session: cancels any in-flight turn and subagents, and makes the read loop exit.
    /// Called by the Ctrl+C handler, and by the inline TUI host (raw-mode Ctrl+C never raises
    /// <see cref="Console.CancelKeyPress"/>).
    /// </summary>
    public void RequestExit()
    {
        _exitRequested = true;

        if (_turnCts is { } cts && !cts.IsCancellationRequested)
        {
            cts.Cancel();
            CancelAllSubagents();
        }

        // Lets the command context and the read loop notice the exit immediately.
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
            () => _cancelRequested,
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
    /// last. Runs on the input thread; the live prompt is cleared before printing so the
    /// confirmation does not get glued onto the half-typed prompt.
    /// </summary>
    private void CycleModel()
    {
        var refs = _runtime.Config.GetAllModelRefs().ToList();
        if (refs.Count == 0)
        {
            _renderer.Warn("No models configured.");
            return;
        }

        var current = refs.FindIndex(r =>
            string.Equals(r, _runtime.ModelRef, StringComparison.OrdinalIgnoreCase));
        var next = refs[(current + 1) % refs.Count];

        if (!_runtime.TrySelectModel(next, out var error))
        {
            _renderer.Warn(error ?? "Unknown model.");
            return;
        }

        if (_runtime.LastConfigWriteError is { } writeError)
            _renderer.Warn($"Could not save the selected model: {writeError}");
    }

    /// <summary>
    /// Footer under the input box: working directory on the first row, model/context status
    /// on the left and the compact key hint on the right of the second row.
    /// </summary>
    private PromptFooter BuildFooter()
    {
        var session = _runtime.Session;
        var usage = session.UsageRatio * 100;
        var separator = _renderer.Theme.StatusSeparator;
        var contextLimit = TokenCountFormatter.Format(_runtime.Model.EffectiveMaxContextTokens);
        var modelLimits = _runtime.Model.MaxTokens is { } maxOutputTokens
            ? $"{contextLimit}|{TokenCountFormatter.Format(maxOutputTokens)}"
            : contextLimit;
        var status = string.Join(separator,
            _runtime.ModelRef,
            $"think:{_runtime.ThinkingEffort ?? "off"}",
            $"ctx:{usage:0.#}% {modelLimits}");

        var hint = string.Join(separator,
            "/help",
            "Ctrl+P model",
            "ESC interrupt",
            "Ctrl+C exit");

        return new PromptFooter(_runtime.WorkingDirectory, status, hint);
    }

    /// <summary>
    /// Live indicator appended to the prompt line: how many background subagents and
    /// commands are still running plus the longest elapsed time, and the todo progress
    /// with the task being worked on. The live prompt repaints several times a second,
    /// so it updates on its own.
    /// </summary>
    private string BuildRunningSuffix()
    {
        var turnActive = _turnTask is not null;
        var runningSubs = _runtime.Subagents.List()
            .Where(t => t.State is SubagentState.Queued or SubagentState.Running)
            .ToList();
        var runningCmds = _runtime.Background.Running;
        var todos = TodoDisplay.Live(_runtime.Session.Todos.Snapshot);
        var queued = _queuedInputs.Count;

        if (!turnActive && runningSubs.Count == 0 && runningCmds.Count == 0 && todos is null && queued == 0)
            return string.Empty;

        var parts = new List<string>(6);
        var icon = _renderer.Theme.BusyIcon;

        if (turnActive)
        {
            var frames = _renderer.Theme.BusyFrames;
            _spinnerFrame = (_spinnerFrame + 1) % frames.Count;
            icon = frames[_spinnerFrame] + " ";
            parts.Add("working");
        }

        if (runningSubs.Count > 0) parts.Add($"sub:{runningSubs.Count}");
        if (runningCmds.Count > 0) parts.Add($"cmd:{runningCmds.Count}");

        var longest = LongestElapsed(runningSubs, runningCmds);
        if (longest is { } elapsed)
            parts.Add(FormatElapsed(elapsed));

        if (todos is not null)
            parts.Add($"todo {todos}");

        if (queued > 0)
            parts.Add($"queued:{queued}");

        return $"{icon}{string.Join(_renderer.Theme.StatusSeparator, parts)}";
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
    /// task and wakes the input prompt; all rendering and session mutation happens on
    /// the main loop thread in <see cref="TryDrainSubagentNotifications"/>.
    /// </summary>
    private void OnSubagentCompleted(SubagentTask task)
    {
        _pendingNotifications.Enqueue(new PendingSubagentEvent(task, IsHelp: false, null));
        _broker?.Wake();
    }

    /// <summary>
    /// Called on a worker thread when a running subagent asks for help mid-run. Queued
    /// and drained like completions; the main agent is notified so it can reply.
    /// </summary>
    private void OnSubagentNotified(SubagentTask task, string message)
    {
        _pendingNotifications.Enqueue(new PendingSubagentEvent(task, IsHelp: true, message));
        _broker?.Wake();
    }

    /// <summary>
    /// Drains queued subagent completions at a safe point (idle, between turns). Prints
    /// one line per task and returns the combined notification message so the caller can
    /// run a turn and let the main agent react to it.
    /// </summary>
    private bool TryDrainSubagentNotifications(out string message)
    {
        message = string.Empty;

        if (_pendingNotifications.IsEmpty)
            return false;

        var delivered = new List<PendingSubagentEvent>();
        while (_pendingNotifications.TryDequeue(out var pending))
            delivered.Add(pending);

        if (delivered.Count == 0)
            return false;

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

        if (sb.Length == 0)
            return false;

        message = sb.ToString();
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Log.Info("repl", "REPL disposed");
        _runtime.Subagents.TaskCompleted -= OnSubagentCompleted;
        _runtime.Subagents.TaskNotified -= OnSubagentNotified;
        _turnCts?.Dispose();
    }
}
