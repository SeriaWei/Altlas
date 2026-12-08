using System.Collections.Concurrent;
using System.Text;
using Altlas.Core;
using Altlas.Core.Configuration;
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
    private string? _lastStatusKey;
    private bool _disposed;

    // Background subagent notification plumbing. Completed tasks are queued by the
    // manager's event (fired on a worker thread) and drained on the main loop thread,
    // so nothing is printed from a non-main thread and the editor can be woken.
    private readonly ConcurrentQueue<SubagentTask> _pendingNotifications = new();
    private volatile bool _wakeRequested;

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

        runtime.SetCallbacks(
            onThinking: chunk => _renderer.ThinkingChunk(chunk),
            onText: chunk => _renderer.AnswerChunk(chunk),
            onCompression: report => _renderer.Info(
                $"Compacted history: {report.MessagesBefore} -> {report.MessagesAfter} messages, " +
                $"~{report.TokensBefore:N0} -> ~{report.TokensAfter:N0} tokens"));

        _commands = CommandLibrary.Build(runtime, history);

        // Live indicator at the prompt: how many background subagents and commands are
        // still running. The editor repaints the row several times a second, so the
        // suffix (and the elapsed time it carries) updates on its own.
        _editor.StatusProvider = BuildRunningSuffix;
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
            string? resumeDraft = null;

            while (true)
            {
                // Surface any subagent completions that arrived since the last iteration.
                await DrainSubagentNotificationsAsync();
                MaybePrintStatus();

                var read = _editor.Read(_renderer.Theme.Prompt, complete: CompleteInput, initialText: resumeDraft);
                resumeDraft = null;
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
            PersistSession();
        }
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
            _renderer.Warn($"Could not save the session: {ex.Message}");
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

        // Background work counts toward the key so the line is reprinted when a task
        // starts or finishes even though model and context did not change.
        var runningSubs = _runtime.Subagents.List().Count(t => t.State is SubagentState.Queued or SubagentState.Running);
        var doneSubs = _runtime.Subagents.List().Count(t => t.State is not (SubagentState.Queued or SubagentState.Running));
        var runningCmds = _runtime.Background.Running.Count;

        var key = $"{_runtime.ModelRef}|{_runtime.ThinkingEffort}|{session.EstimatedTokens / 1000}|{session.IsCompressed}|{runningSubs}|{doneSubs}|{runningCmds}";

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
    /// commands are still running plus the longest elapsed time, so time visibly passes
    /// while long work runs. Empty when nothing is running.
    /// </summary>
    private string BuildRunningSuffix()
    {
        var runningSubs = _runtime.Subagents.List()
            .Where(t => t.State is SubagentState.Queued or SubagentState.Running)
            .ToList();
        var runningCmds = _runtime.Background.Running;

        if (runningSubs.Count == 0 && runningCmds.Count == 0)
            return string.Empty;

        var parts = new List<string>(2);
        if (runningSubs.Count > 0) parts.Add($"sub:{runningSubs.Count}");
        if (runningCmds.Count > 0) parts.Add($"cmd:{runningCmds.Count}");

        var longest = LongestElapsed(runningSubs, runningCmds);
        if (longest is { } elapsed)
            parts.Add(FormatElapsed(elapsed));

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
        _pendingNotifications.Enqueue(task);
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

        var delivered = new List<SubagentTask>();
        while (_pendingNotifications.TryDequeue(out var task))
            delivered.Add(task);

        if (delivered.Count == 0)
            return;

        // The editor's row still shows the half-typed prompt; clear it so the
        // notification does not get glued onto it.
        _editor.ClearInputRow();

        foreach (var task in delivered)
            _renderer.Info(FormatCompletionLine(task));

        var message = BuildNotificationMessage(delivered);
        await RunTurnAsync(message);
    }

    private static string FormatCompletionLine(SubagentTask task) => task.State switch
    {
        SubagentState.Completed when task.Result is { } r =>
            $"Subagent {task.Id} ({task.Definition.Name}) finished: " +
            $"{r.Turns} turn(s), {r.ToolCalls} tool call(s), {r.Elapsed.TotalSeconds:0.#}s",
        SubagentState.Failed =>
            $"Subagent {task.Id} ({task.Definition.Name}) failed: {Summarize(task.Error, 120)}",
        SubagentState.Cancelled =>
            $"Subagent {task.Id} ({task.Definition.Name}) was cancelled",
        _ =>
            $"Subagent {task.Id} ({task.Definition.Name}) is {task.State}",
    };

    /// <summary>
    /// Builds the message handed to the main agent's model describing completed subagents.
    /// Results are the payload the agent needs; failures/cancellations are summarized.
    /// </summary>
    private static string BuildNotificationMessage(IReadOnlyList<SubagentTask> tasks)
    {
        var sb = new StringBuilder();
        sb.Append("[System notification] The following background subagent task(s) finished. ");
        sb.Append("Use their results to continue; no need to call GetSubagentResult for these ids.\n\n");

        foreach (var task in tasks)
        {
            sb.Append("### ").Append(task.Id).Append(" (").Append(task.Definition.Name).Append(") - ")
              .Append(task.State).Append('\n');

            switch (task.State)
            {
                case SubagentState.Completed when task.Result is { } r:
                    sb.Append("Task: ").Append(Summarize(task.TaskDescription, 200)).Append('\n');
                    sb.Append(r.Truncated ? "Result (truncated):\n" : "Result:\n").Append(r.Result).Append('\n');
                    break;
                case SubagentState.Failed:
                    sb.Append("Error: ").Append(task.Error).Append('\n');
                    break;
                case SubagentState.Cancelled:
                    sb.Append("The task was cancelled before it produced a result.\n");
                    break;
            }

            sb.Append('\n');
        }

        return sb.ToString().TrimEnd();
    }

    private static string Summarize(string? text, int max)
    {
        if (string.IsNullOrEmpty(text))
            return "(none)";

        var flat = text.Replace("\r", string.Empty).Replace("\n", " ");
        return flat.Length > max ? flat[..(max - 1)] + "…" : flat;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _runtime.Subagents.TaskCompleted -= OnSubagentCompleted;
        _turnCts?.Dispose();
    }
}
