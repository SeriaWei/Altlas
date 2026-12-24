using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text;
using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Core.Subagents;
using Altlas.Gui.Models;
using Altlas.Gui.Services;
using Altlas.Host;
using Avalonia.Threading;
using Microsoft.Extensions.AI;

namespace Altlas.Gui.ViewModels;

public partial class MainViewModel : ObservableObject, ICommandApproval, IQuestionPrompt, IDisposable
{
    private readonly AgentSessionService? _service;

    private ThinkingItem? _currentThinking;
    private AssistantMessageItem? _currentAssistant;
    private readonly Queue<ToolCallItem> _runningTools = new();
    private readonly object _streamGate = new();
    private DispatcherTimer? _flushTimer;
    private DispatcherTimer? _statusTimer;

    /// <summary>Drives the live seconds on the newest rate-limit notice.</summary>
    private DispatcherTimer? _retryCountdown;
    private SystemMessageItem? _retryCountdownItem;
    private RetryInfo? _retryCountdownInfo;
    private bool _disposed;
    private TaskCompletionSource<CommandApprovalResult>? _approvalTcs;
    private TaskCompletionSource<QuestionResult>? _questionTcs;

    // Command-approval dialog state. Raised from a worker thread while a turn is running;
    // the UI shows the overlay until the user clicks Approve or Deny.
    [ObservableProperty]
    private bool _isApprovalPending;

    [ObservableProperty]
    private string _approvalCommand = string.Empty;

    [ObservableProperty]
    private string _approvalReasons = string.Empty;

    // Structured-question dialog state. The AskQuestion tool pauses on a worker thread until
    // the user submits or cancels the overlay.
    [ObservableProperty]
    private bool _isQuestionPending;

    public ObservableCollection<QuestionPromptVm> PendingQuestions { get; } = new();

    // Completed subagent results and mid-run help requests waiting to be injected into
    // the main conversation. Delivery starts a new turn, so it is deferred while a turn
    // is already running.
    private readonly ConcurrentQueue<PendingSubagentDelivery> _pendingSubagentResults = new();
    private bool _deliveringSubagentResults;

    // Live sidebar rows keyed by task id, with their event handlers so subscriptions can
    // be released when a task finishes or is pruned. Touched only on the UI thread.
    private readonly Dictionary<string, SubagentRow> _subagentRows = new();
    private readonly Dictionary<string, Action<SubagentEvent>> _subagentLiveHandlers = new();

    /// <summary>A queued delivery: a finished task's result or a running task's help request.</summary>
    private readonly record struct PendingSubagentDelivery(SubagentTask Task, bool IsHelp, string? HelpMessage);

    public ChatItemCollection Items { get; } = new();
    public ObservableCollection<SessionRow> Sessions { get; } = new();
    public ObservableCollection<ModelRow> Models { get; } = new();
    public ObservableCollection<SubagentRow> Subagents { get; } = new();
    public ObservableCollection<CommandRow> Commands { get; } = new();
    public ObservableCollection<string> ChangedFiles { get; } = new();

    // The plan the agent is working through. Rebuilt from a snapshot on every change, so
    // the view never sees the list mid-mutation; the source list is re-bound whenever the
    // session (and with it the list) is replaced.
    public ObservableCollection<TodoRow> Todos { get; } = new();
    private TodoList? _todos;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendAsync))]
    private string _inputText = string.Empty;

    // Slash-command popup state. Suggestions pair the command text ("/model") with a hint
    // ("[ref]"); the popup is shown whenever the input starts with "/" and the first token
    // is still being typed.
    public ObservableCollection<Suggestion> CommandSuggestions { get; } = new();

    private bool _suppressSuggest;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCommandSuggestions))]
    private bool _showCommandSuggestions;

    [ObservableProperty]
    private int _selectedCommandIndex = -1;

    public bool HasCommandSuggestions => ShowCommandSuggestions && CommandSuggestions.Count > 0;

    /// <summary>Popup row: "/model [ref]" plus its hint. Carries the highlight flag.</summary>
    public sealed partial class Suggestion : ObservableObject
    {
        public Suggestion(string text, string hint)
        {
            Text = text;
            Hint = hint;
        }

        public string Text { get; }
        public string Hint { get; }

        [ObservableProperty]
        private bool _isSelected;
    }

    /// <summary>One command offered by the popup: name, argument hint, summary.</summary>
    public sealed record SlashCommandInfo(string Name, string Usage, string Summary);

    /// <summary>
    /// The slash commands offered by the popup: name, argument hint, and one-line summary.
    /// Kept in sync with <see cref="RunSlashAsync"/>.
    /// </summary>
    public static IReadOnlyList<SlashCommandInfo> SlashCommands { get; } =
    [
        new("help", "", "Show available commands"),
        new("clear", "", "Clear the conversation (alias: new)"),
        new("model", "[ref]", "Show or switch the model (alias: m)"),
        new("thinking", "[level]", "Show or set reasoning effort (alias: think)"),
        new("compact", "[focus]", "Compress the conversation now (alias: compress)"),
        new("undo", "", "Undo the file changes of the last turn (alias: revert)"),
        new("todos", "", "Show the plan and progress of the current session"),
        new("agents", "", "Reload instructions from AGENTS.md"),
        new("cwd", "[path]", "Show or switch the working directory (alias: cd)"),
        new("config", "", "Show the active configuration"),
        new("exit", "", "Exit Altlas (alias: quit)"),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendAsync))]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isBusy;

    // Live turn indicator: a braille spinner cycled above the composer while a turn runs,
    // so a long model wait still looks alive.
    private static readonly string[] BusyFrames = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"];
    private DispatcherTimer? _busySpinner;
    private int _busyFrame;

    [ObservableProperty]
    private string _busyGlyph = BusyFrames[0];

    [ObservableProperty]
    private bool _sidebarOpen = true;

    [ObservableProperty]
    private bool _isDark = true;

    [ObservableProperty]
    private string? _startupError;

    // status bar
    [ObservableProperty] private string _modelLabel = "";
    [ObservableProperty] private string _thinkingLabel = "off";
    [ObservableProperty] private string _contextLabel = "ctx 0%";
    [ObservableProperty] private int _contextPercent;
    [ObservableProperty] private bool _isCompressed;
    [ObservableProperty] private string _workingDirectory = "";
    [ObservableProperty] private string _backgroundLabel = "";
    [ObservableProperty] private bool _hasBackground;

    // todo panel / status bar
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTodos))]
    private int _todoCount;

    [ObservableProperty] private string _todoSummary = "";
    [ObservableProperty] private string _todoCurrent = "";
    [ObservableProperty] private int _todoPercent;
    [ObservableProperty] private bool _todosAllCompleted;

    /// <summary>True when there is a plan worth showing.</summary>
    public bool HasTodos => TodoCount > 0;

    public bool CanSendAsync => !IsBusy && !string.IsNullOrWhiteSpace(InputText);
    public bool IsIdle => !IsBusy;

    /// <summary>Effort levels offered by the active model, each carrying its selected flag.</summary>
    public ObservableCollection<ThinkingRow> ThinkingLevels { get; } = new();

    /// <summary>Example prompts shown on the empty welcome screen.</summary>
    public IReadOnlyList<string> PromptIdeas { get; } =
    [
        "Explain this codebase",
        "Find and fix a bug",
        "Write tests for a file",
    ];

    [ObservableProperty]
    private bool _showHero = true;

    [ObservableProperty]
    private string _readySummary = "";

    private MainViewModel(AgentSessionService? service) => _service = service;

    /// <summary>Boots the runtime exactly like the CLI does, returning a ready VM.</summary>
    public static MainViewModel Create()
    {
        try
        {
            var workingDirectory = Environment.CurrentDirectory;
            // Locate already falls back to ~/.altlas/config.json and the installed defaults.
            var location = ConfigLocator.Locate(null, workingDirectory);
            if (location is null)
                return ErrorVm("No configuration file found. Create ~/.altlas/config.json (run `altlas init`).");

            var config = ConfigLocator.Load(location);
            if (config.Providers.Count == 0)
                return ErrorVm($"'{location.Path}' defines no providers.");

            var credentials = CredentialResolver.Resolve(config);

            // The runtime (and therefore its chat clients) is built before the view model
            // exists, so relay rate-limit notices through a holder wired up right below.
            Action<RetryInfo>? relay = null;
            var runtime = new AgentRuntime(
                config,
                location,
                credentials,
                workingDirectory,
                onRetry: info => relay?.Invoke(info),
                sessionId: Program.SessionId);
            var service = new AgentSessionService(runtime);
            var vm = new MainViewModel(service);
            relay = info => vm.AddRetryNotice(info);
            vm.Initialize();
            return vm;
        }
        catch (Exception ex)
        {
            // The startup banner already surfaces this; the log keeps the stack.
            Log.Error("gui", "Startup failed", ex);
            return ErrorVm($"Startup failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static MainViewModel ErrorVm(string message)
    {
        // The startup-error banner in the chat area already surfaces this; do not also
        // add a transcript item, or the message renders twice.
        return new MainViewModel(null) { StartupError = message };
    }

    private void Initialize()
    {
        var s = _service!;
        s.ToolCall += OnToolCall;
        s.ToolResult += OnToolResult;
        s.ThinkingChunk += OnThinkingChunk;
        s.TextChunk += OnTextChunk;
        s.Compressed += OnCompressed;
        s.SubagentCompleted += OnSubagentCompleted;
        s.SubagentStarted += OnSubagentStarted;
        s.SubagentNotified += OnSubagentNotified;
        s.TurnStarted += OnTurnStarted;
        s.TurnEnded += OnTurnEnded;

        // Risky shell commands pause here until the user approves or denies them.
        s.Runtime.SetCommandApproval(this);
        s.Runtime.SetQuestionPrompt(this);

        // Streaming commit: fold chunks into blocks and refresh only the tail block ~16x/s.
        _flushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _flushTimer.Tick += (_, _) => FlushStreaming();
        _flushTimer.Start();

        // Status refresh: background work and context usage change without a turn.
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
        _statusTimer.Tick += (_, _) => RefreshStatus();
        _statusTimer.Start();

        RefreshModelList();
        RefreshSessionList();
        RefreshStatus();
        BindTodos();

        var report = AgentsMdLoader.LoadReport(s.WorkingDirectory);
        ReadySummary = $"{s.ModelDisplayName} · {s.ModelRef} · " +
            (report.Found ? $"{report.FileCount} AGENTS.md" : "no AGENTS.md");
    }

    /// <summary>Runs the spinner only while a turn (or a compaction) is active.</summary>
    partial void OnIsBusyChanged(bool value)
    {
        if (value)
        {
            _busySpinner ??= CreateBusySpinner();
            _busySpinner.Start();
            return;
        }

        _busySpinner?.Stop();
        _busyFrame = 0;
        BusyGlyph = BusyFrames[0];
    }

    private DispatcherTimer CreateBusySpinner()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        timer.Tick += (_, _) =>
        {
            _busyFrame = (_busyFrame + 1) % BusyFrames.Length;
            BusyGlyph = BusyFrames[_busyFrame];
        };
        return timer;
    }

    // --------------------------------------------------------------- streaming

    private static void OnUi(Action a)
    {
        if (Dispatcher.UIThread.CheckAccess()) a();
        else Dispatcher.UIThread.Post(a);
    }

    /// <summary>
    /// Appends a system notice to the transcript from outside the UI thread.
    /// Used for rate-limit retries, which surface while a turn is still running.
    /// </summary>
    public void AddSystemNotice(string text, SystemNoticeKind kind) => OnUi(() =>
        Items.Add(new SystemMessageItem(text, kind)));

    /// <summary>
    /// Adds a retry notice whose text ticks down the remaining seconds on a timer, so the
    /// wait is visibly counting rather than a frozen "retry 1/5 in 5s". Replaces any countdown
    /// already running (consecutive retries supersede each other), settling the old notice on
    /// its full-delay wording so it does not linger on a stale partial second. The timer is
    /// re-armed for the next whole-second boundary instead of polling, so it wakes once per
    /// visible tick.
    /// </summary>
    public void AddRetryNotice(RetryInfo info) => OnUi(() =>
    {
        FinishRetryCountdown();

        if (_disposed)
            return;

        var item = new SystemMessageItem(info.ToNotice(), SystemNoticeKind.Warning);
        Items.Add(item);

        var now = DateTimeOffset.UtcNow;
        var deadline = now + info.Delay;

        var timer = new DispatcherTimer();
        _retryCountdown = timer;
        _retryCountdownItem = item;
        _retryCountdownInfo = info;

        void ScheduleNext(DateTimeOffset at)
        {
            var delay = RetryCountdown.DelayUntilNextTick(deadline, at);
            if (delay <= TimeSpan.Zero)
            {
                FinishRetryCountdown();
                return;
            }

            // A few milliseconds past the boundary so the tick lands on the new whole
            // second instead of firing just before it and seeing the same reading.
            timer.Interval = delay + TimeSpan.FromMilliseconds(20);
        }

        timer.Tick += (_, _) =>
        {
            if (!ReferenceEquals(_retryCountdown, timer))
            {
                timer.Stop();
                return;
            }

            var at = DateTimeOffset.UtcNow;
            if (RetryCountdown.Remaining(deadline, at) <= TimeSpan.Zero)
            {
                FinishRetryCountdown();
                return;
            }

            item.Text = RetryCountdown.Text(info, deadline, at);
            ScheduleNext(at);
        };

        ScheduleNext(now);
        timer.Start();
    });

    /// <summary>
    /// Stops the current countdown, if any, and settles its notice on the full-delay wording.
    /// Runs when the wait ends, when a newer retry supersedes the notice, and on dispose.
    /// </summary>
    private void FinishRetryCountdown()
    {
        _retryCountdown?.Stop();
        _retryCountdown = null;

        if (_retryCountdownItem is { } item && _retryCountdownInfo is { } info)
            item.Text = info.ToNotice();

        _retryCountdownItem = null;
        _retryCountdownInfo = null;
    }

    private void OnTurnStarted() => OnUi(() =>
    {
        IsBusy = true;
        _currentThinking = null;
        _currentAssistant = null;
        lock (_runningTools) _runningTools.Clear();
    });

    private void OnThinkingChunk(string chunk) => OnUi(() =>
    {
        if (_currentThinking is null)
        {
            _currentAssistant = null; // a new answer bubble starts fresh after thinking
            _currentThinking = new ThinkingItem();
            Items.Add(_currentThinking);
        }
        _currentThinking.Append(chunk);
    });

    private void OnTextChunk(string chunk) => OnUi(() =>
    {
        CloseThinking();
        if (_currentAssistant is null)
        {
            _currentAssistant = new AssistantMessageItem { IsStreaming = true };
            Items.Add(_currentAssistant);
        }
        _currentAssistant.Append(chunk);
    });

    private void OnToolCall(ToolCallInfo call) => OnUi(() =>
    {
        CloseThinking();
        CloseAnswer();
        var item = new ToolCallItem(call.ToolName, call.ArgumentSummary);
        Items.Add(item);
        lock (_runningTools) _runningTools.Enqueue(item);
    });

    private void OnToolResult(ToolResultInfo result) => OnUi(() =>
    {
        ToolCallItem? match = null;
        lock (_runningTools)
        {
            // Prefer the oldest running card with the same tool name; fall back to oldest.
            match = _runningTools.FirstOrDefault(t => t.ToolName == result.ToolName)
                    ?? _runningTools.FirstOrDefault();
            if (match is not null)
                _runningTools.Dequeue();
        }

        if (match is null)
        {
            match = new ToolCallItem(result.ToolName, string.Empty);
            Items.Add(match);
        }
        match.Complete(result.Summary, result.RawResult, result.Elapsed, result.Outcome);
    });

    private void OnCompressed(CompressionReport report) => OnUi(() =>
    {
        if (!report.Performed)
            return;

        CloseThinking();
        CloseAnswer();
        Items.Add(new SystemMessageItem(
            $"Compacted history: {report.MessagesBefore} → {report.MessagesAfter} messages, " +
            $"~{report.TokensBefore:N0} → ~{report.TokensAfter:N0} tokens",
            SystemNoticeKind.Info));
    });

    private void OnSubagentCompleted(SubagentTask task) => OnUi(() =>
    {
        // Show the same one-line status the CLI prints; the result itself is delivered
        // to the model below, and its reply is what the user sees next.
        Items.Add(new SystemMessageItem(
            SubagentNotifications.FormatCompletionLine(task),
            task.State == SubagentState.Completed
                ? SystemNoticeKind.Success
                : task.State == SubagentState.Failed
                    ? SystemNoticeKind.Error
                    : SystemNoticeKind.Warning));

        _pendingSubagentResults.Enqueue(new PendingSubagentDelivery(task, IsHelp: false, null));
        RefreshStatus();
        _ = DeliverPendingSubagentResultsAsync();
    });

    /// <summary>
    /// A task was created: add its live sidebar row and subscribe to its event stream so
    /// state, activity, and transcript update while it runs.
    /// </summary>
    private void OnSubagentStarted(SubagentTask task) => OnUi(() =>
    {
        if (_subagentRows.ContainsKey(task.Id))
            return;

        var row = new SubagentRow(task);
        _subagentRows[task.Id] = row;
        SubscribeSubagentLive(task);
        Subagents.Insert(0, row);
        TrimSubagentRows();
        RefreshStatus();
    });

    /// <summary>
    /// A running subagent asked for help (NotifyParent). Surface it to the user and queue
    /// it for delivery to the model so the main agent can reply via MessageSubagent.
    /// </summary>
    private void OnSubagentNotified(SubagentTask task, string message) => OnUi(() =>
    {
        Items.Add(new SystemMessageItem(
            SubagentNotifications.FormatHelpLine(task, message),
            SystemNoticeKind.Warning));

        _pendingSubagentResults.Enqueue(new PendingSubagentDelivery(task, IsHelp: true, message));
        _ = DeliverPendingSubagentResultsAsync();
    });

    /// <summary>Wires a task's live events into its sidebar row.</summary>
    private void SubscribeSubagentLive(SubagentTask task)
    {
        void Handler(SubagentEvent e) => OnUi(() => OnSubagentLiveEvent(task, e));
        _subagentLiveHandlers[task.Id] = Handler;
        task.LiveEvent += Handler;
    }

    private void UnsubscribeSubagentLive(string id)
    {
        if (_subagentLiveHandlers.TryGetValue(id, out var handler))
        {
            if (_subagentRows.TryGetValue(id, out var row))
                row.Task.LiveEvent -= handler;
            _subagentLiveHandlers.Remove(id);
        }
    }

    /// <summary>
    /// Applies one live event to the row: refresh the header fields, rebuild the expanded
    /// transcript on discrete events, and release the subscription once the task ends.
    /// </summary>
    private void OnSubagentLiveEvent(SubagentTask task, SubagentEvent e)
    {
        if (!_subagentRows.TryGetValue(task.Id, out var row))
            return;

        row.UpdateLive();

        if (row.IsExpanded && e is SubagentEvent.ToolCallStarted
            or SubagentEvent.ToolCallCompleted
            or SubagentEvent.StateChanged
            or SubagentEvent.SteeringQueued)
        {
            row.RebuildLines();
        }

        if (task.IsTerminal)
        {
            row.RebuildLines();
            UnsubscribeSubagentLive(task.Id);
        }
    }

    /// <summary>
    /// Injects completed subagent results into the main conversation and runs a turn so
    /// the model can act on them. Deferred while another turn is active; <see cref="OnTurnEnded"/>
    /// calls it again once the turn finishes. All calls happen on the UI thread.
    /// </summary>
    private async Task DeliverPendingSubagentResultsAsync()
    {
        if (_service is null || _deliveringSubagentResults || IsBusy || _service.IsTurnActive)
            return;

        if (_pendingSubagentResults.IsEmpty)
            return;

        _deliveringSubagentResults = true;

        try
        {
            var delivered = new List<PendingSubagentDelivery>();
            while (_pendingSubagentResults.TryDequeue(out var item))
                delivered.Add(item);

            if (delivered.Count == 0)
                return;

            var completions = delivered.Where(d => !d.IsHelp).Select(d => d.Task).ToList();
            var helps = delivered.Where(d => d.IsHelp).ToList();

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

            await _service.RunTurnAsync(sb.ToString(), isNotification: true);
        }
        catch (Exception ex)
        {
            Items.Add(new SystemMessageItem(
                $"Could not deliver subagent result: {ex.GetType().Name}: {ex.Message}",
                SystemNoticeKind.Error));
        }
        finally
        {
            _deliveringSubagentResults = false;

            // More results may have arrived while the delivery turn was running.
            if (_service is not null &&
                !_pendingSubagentResults.IsEmpty &&
                !IsBusy &&
                !_service.IsTurnActive)
                _ = DeliverPendingSubagentResultsAsync();
        }
    }

    private void OnTurnEnded(TurnResult result) => OnUi(() =>
    {
        FlushStreaming();
        CloseThinking();
        CloseAnswer();
        IsBusy = false;

        if (result.Cancelled)
            Items.Add(new SystemMessageItem("Turn cancelled.", SystemNoticeKind.Warning));
        else if (string.IsNullOrEmpty(result.Text) && result.ToolCalls == 0)
            Items.Add(new SystemMessageItem("The model returned an empty response.", SystemNoticeKind.Info));
        else if (string.IsNullOrEmpty(result.Text))
            Items.Add(new SystemMessageItem(
                $"The turn stopped after {result.ToolCalls} tool call(s) without a reply from the model. " +
                "Send a message (for example \"continue\") to resume.",
                SystemNoticeKind.Warning));

        // Auto-save after every turn so a crash never loses the conversation.
        if (_service is not null && _service.Runtime.Session.OriginalHistory.Count > 0)
        {
            try
            {
                _service.SaveSession();
            }
            catch (Exception ex) when (ex is System.IO.IOException or System.UnauthorizedAccessException)
            {
                Items.Add(new SystemMessageItem($"Could not save the session: {ex.Message}", SystemNoticeKind.Warning));
            }
        }

        RefreshChangedFiles();
        RefreshSessionList();

        // A subagent may have finished while this turn was running; deliver it now.
        _ = DeliverPendingSubagentResultsAsync();
    });

    private void FlushStreaming()
    {
        _currentThinking?.Commit();
        _currentAssistant?.Commit();
    }

    private void CloseThinking()
    {
        if (_currentThinking is null) return;
        _currentThinking.Finish();
        _currentThinking = null;
    }

    private void CloseAnswer()
    {
        if (_currentAssistant is null) return;
        _currentAssistant.Finish();
        _currentAssistant = null;
    }

    // --------------------------------------------------------------- commands

    [RelayCommand]
    private async Task SendAsync()
    {
        if (_service is null) return;
        var text = InputText.Trim();
        if (text.Length == 0 || IsBusy) return;

        if (text[0] == '/')
        {
            InputText = string.Empty;
            ShowCommandSuggestions = false;
            var command = text[1..].Trim();
            await RunSlashAsync(command);
            // Clearing already restored the welcome screen; every other command replaces it
            // with its output.
            if (!command.StartsWith("clear", StringComparison.OrdinalIgnoreCase) &&
                !command.StartsWith("new", StringComparison.OrdinalIgnoreCase))
                ShowHero = false;
            return;
        }

        InputText = string.Empty;
        ShowHero = false;
        Items.Add(new UserMessageItem(text));
        ScrollToEndRequested?.Invoke();

        try
        {
            await _service.RunTurnAsync(text);
        }
        catch (Exception ex)
        {
            Items.Add(new SystemMessageItem($"{ex.GetType().Name}: {ex.Message}", SystemNoticeKind.Error));
        }
        finally
        {
            ScrollToEndRequested?.Invoke();
        }
    }

    [RelayCommand]
    private void Stop() => _service?.CancelTurn();

    // ------------------------------------------------------- command approval

    /// <summary>
    /// Called by the tool guard from a worker thread when a shell command may touch files
    /// outside the working directory. Posts the dialog to the UI thread and waits for the
    /// user's answer or cancellation.
    /// </summary>
    public Task<CommandApprovalResult> RequestAsync(CommandApprovalRequest request, CancellationToken ct = default)
    {
        if (_disposed)
            return Task.FromResult(CommandApprovalResult.Deny("The application is closing."));

        var tcs = new TaskCompletionSource<CommandApprovalResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
            {
                tcs.TrySetResult(CommandApprovalResult.Deny("The application is closing."));
                return;
            }

            _approvalTcs?.TrySetResult(CommandApprovalResult.Deny("Superseded by another approval prompt."));
            _approvalTcs = tcs;
            ApprovalCommand = request.Command;
            ApprovalReasons = string.Join("\n", request.Reasons);
            IsApprovalPending = true;
        });

        if (ct.CanBeCanceled)
        {
            var registration = ct.Register(() => Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_approvalTcs, tcs))
                    return;

                CloseApproval(CommandApprovalResult.Deny("Confirmation was cancelled."));
            }));

            _ = tcs.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        }

        return tcs.Task;
    }

    [RelayCommand]
    private void ApproveApproval() => CloseApproval(CommandApprovalResult.Allow);

    [RelayCommand]
    private void DenyApproval() => CloseApproval(CommandApprovalResult.Deny("The user denied the command."));

    private void CloseApproval(CommandApprovalResult result)
    {
        var tcs = _approvalTcs;
        _approvalTcs = null;
        IsApprovalPending = false;
        ApprovalCommand = string.Empty;
        ApprovalReasons = string.Empty;
        tcs?.TrySetResult(result);
    }

    // ------------------------------------------------------- structured questions

    /// <summary>
    /// Called by the AskQuestion tool from a worker thread. Posts the question overlay to
    /// the UI thread and waits for the user's answer, cancellation, or turn cancellation.
    /// </summary>
    public Task<QuestionResult> AskAsync(QuestionRequest request, CancellationToken ct = default)
    {
        if (_disposed)
            return Task.FromResult(FailedQuestion("The application is closing."));

        var tcs = new TaskCompletionSource<QuestionResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
            {
                tcs.TrySetResult(FailedQuestion("The application is closing."));
                return;
            }

            _questionTcs?.TrySetResult(FailedQuestion("Superseded by another question prompt."));
            _questionTcs = tcs;
            PendingQuestions.Clear();
            for (var i = 0; i < request.Questions.Count; i++)
                PendingQuestions.Add(new QuestionPromptVm(i, request.Questions[i]));
            IsQuestionPending = true;
        });

        if (ct.CanBeCanceled)
        {
            var registration = ct.Register(() => Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_questionTcs, tcs))
                    return;

                CloseQuestions(FailedQuestion("The question was cancelled."));
            }));

            _ = tcs.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        }

        return tcs.Task;
    }

    [RelayCommand]
    private void SubmitQuestions()
    {
        if (_questionTcs is null)
            return;

        var answers = PendingQuestions
            .Select(q => new QuestionAnswer(q.Header, q.Question, q.SelectedLabels, q.CustomAnswer))
            .ToList();

        CloseQuestions(new QuestionResult(true, answers));
    }

    [RelayCommand]
    private void CancelQuestions() => CloseQuestions(FailedQuestion("The user cancelled the question."));

    private static QuestionResult FailedQuestion(string reason) =>
        new(false, Array.Empty<QuestionAnswer>(), reason);

    private void CloseQuestions(QuestionResult result)
    {
        var tcs = _questionTcs;
        _questionTcs = null;
        IsQuestionPending = false;
        PendingQuestions.Clear();
        tcs?.TrySetResult(result);
    }

    [RelayCommand]
    private void NewSession()
    {
        // Persist first so the previous conversation stays resumable.
        var savedId = _service?.NewSession(saveCurrent: true);
        Items.Clear();
        ChangedFiles.Clear();
        _currentThinking = null;
        _currentAssistant = null;
        ShowHero = true;
        Items.Add(new SystemMessageItem(savedId is null
            ? "Started a new session."
            : $"Started a new session. Previous conversation saved as {savedId}.",
            SystemNoticeKind.Success));
        RefreshSessionList();

        // The new session starts with its own (empty) plan.
        BindTodos();
    }

    [RelayCommand]
    private void ResumeSession(SessionRow? row)
    {
        if (_service is null || row is null) return;
        if (!_service.ResumeSession(row.Id))
        {
            Items.Add(new SystemMessageItem($"Session '{row.Id}' not found.", SystemNoticeKind.Error));
            return;
        }

        Items.Clear();
        ShowHero = false;
        _currentThinking = null;
        _currentAssistant = null;
        LoadSession(_service.Runtime.Session);

        Items.Add(new SystemMessageItem(
            $"Resumed {row.Id} · {_service.Runtime.Session.OriginalHistory.Count} message(s) · cwd {_service.WorkingDirectory}",
            SystemNoticeKind.Success));
        ScrollToEndRequested?.Invoke();
    }

    /// <summary>
    /// Replays a loaded session. Newer sessions carry a display transcript captured from the
    /// live turn (thinking blocks, tool cards, timings); older sessions fall back to messages.
    /// </summary>
    private void LoadSession(SessionManager session)
    {
        if (session.Transcript.Count > 0)
            LoadTranscript(session.Transcript);
        else
            LoadHistory(session.OriginalHistory);

        // A resumed session brings its own plan, so the panel follows the new list.
        BindTodos();
    }

    private void LoadTranscript(IReadOnlyList<TranscriptEvent> events)
    {
        var running = new List<ToolCallItem>();

        foreach (var ev in events)
        {
            switch (ev.Kind)
            {
                case TranscriptEventKind.User:
                    Items.Add(new UserMessageItem(ev.Text));
                    break;

                case TranscriptEventKind.Assistant:
                {
                    var assistant = new AssistantMessageItem();
                    assistant.SetMarkdown(ev.Text);
                    Items.Add(assistant);
                    break;
                }

                case TranscriptEventKind.Thinking:
                {
                    var thinking = new ThinkingItem();
                    thinking.SetMarkdown(ev.Text);
                    Items.Add(thinking);
                    break;
                }

                case TranscriptEventKind.ToolCall:
                {
                    var card = new ToolCallItem(ev.ToolName ?? "tool", ev.Text);
                    Items.Add(card);
                    running.Add(card);
                    break;
                }

                case TranscriptEventKind.ToolResult:
                {
                    var match = running.FirstOrDefault(t => t.ToolName == ev.ToolName)
                                ?? running.FirstOrDefault();
                    if (match is not null)
                    {
                        running.Remove(match);
                    }
                    else
                    {
                        match = new ToolCallItem(ev.ToolName ?? "tool", string.Empty);
                        Items.Add(match);
                    }

                    match.Complete(
                        ev.Summary ?? string.Empty,
                        ev.Text,
                        TimeSpan.FromMilliseconds(ev.ElapsedMilliseconds),
                        ev.Outcome);
                    break;
                }

                case TranscriptEventKind.System:
                    Items.Add(new SystemMessageItem(ev.Text, SystemNoticeKind.Info));
                    break;
            }
        }
    }

    /// <summary>
    /// Replays a persisted conversation that predates display transcripts. Each message is
    /// rendered by role — user prompt, assistant answer, or a tool card — mirroring the CLI's
    /// <c>HistoryRenderer.RenderHistory</c> fallback.
    /// </summary>
    private void LoadHistory(IReadOnlyList<ChatMessage> messages)
    {
        foreach (var msg in messages)
        {
            var role = msg.Role.Value;
            var text = string.IsNullOrWhiteSpace(msg.Text) ? SessionManager.Describe(msg) : msg.Text;
            if (string.IsNullOrWhiteSpace(text))
                continue;

            if (role.Equals("user", StringComparison.OrdinalIgnoreCase))
                Items.Add(new UserMessageItem(text));
            else if (role.Equals("assistant", StringComparison.OrdinalIgnoreCase))
            {
                var assistant = new AssistantMessageItem();
                assistant.SetMarkdown(text);
                Items.Add(assistant);
            }
            else if (role.Equals("tool", StringComparison.OrdinalIgnoreCase))
            {
                var card = new ToolCallItem("tool", string.Empty);
                card.Complete(Preview(text), Preview(text, 6000), TimeSpan.Zero, ToolOutcome.Success);
                Items.Add(card);
            }
            else
                Items.Add(new SystemMessageItem($"[{role}] {text}", SystemNoticeKind.Info));
        }
    }

    private static string Preview(string value, int max = 800) =>
        value.Length > max ? value[..max] + $"\n… [truncated {value.Length - max} chars]" : value;

    [RelayCommand]
    private void SelectModel(ModelRow? row)
    {
        if (_service is null || row is null) return;
        if (_service.TrySelectModel(row.Ref, out var error))
        {
            Items.Add(new SystemMessageItem($"Switched to {_service.ModelDisplayName} ({_service.ModelRef})",
                SystemNoticeKind.Success));
            if (_service.LastConfigWriteError is { } writeError)
                Items.Add(new SystemMessageItem(writeError, SystemNoticeKind.Warning));
            RefreshModelList();
            RefreshStatus();
        }
        else
        {
            Items.Add(new SystemMessageItem(error ?? "Unknown model.", SystemNoticeKind.Error));
        }
    }

    [RelayCommand]
    private void SetThinking(string? level)
    {
        if (_service is null || level is null) return;

        try
        {
            _service.SetThinking(level);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            Items.Add(new SystemMessageItem(ex.Message, SystemNoticeKind.Error));
            return;
        }

        Items.Add(new SystemMessageItem($"Thinking effort: {_service.ThinkingEffort ?? "off"}",
            SystemNoticeKind.Success));
        if (_service.LastConfigWriteError is { } writeError)
            Items.Add(new SystemMessageItem(writeError, SystemNoticeKind.Warning));
        RefreshStatus();
    }

    [RelayCommand]
    private Task CompactAsync() => CompactCoreAsync(null);

    private async Task CompactCoreAsync(string? focus)
    {
        if (_service is null)
            return;

        if (IsBusy || _service.IsTurnActive)
        {
            Items.Add(new SystemMessageItem(
                "Wait for the current turn to finish before compacting.",
                SystemNoticeKind.Info));
            return;
        }

        if (_service.Runtime.Session.CompressedHistory.Count == 0)
        {
            Items.Add(new SystemMessageItem("Nothing to compact.", SystemNoticeKind.Info));
            return;
        }

        IsBusy = true;
        Items.Add(new SystemMessageItem(
            focus is null ? "Compacting the conversation..." : $"Compacting (focus: {focus})...",
            SystemNoticeKind.Info));

        try
        {
            var report = await _service.CompactAsync(focus);
            if (!report.Performed)
            {
                Items.Add(new SystemMessageItem(
                    "Nothing to compact yet; the current tail already covers the conversation.",
                    SystemNoticeKind.Info));
                return;
            }

            Items.Add(new SystemMessageItem(
                $"Compacted {report.MessagesBefore} → {report.MessagesAfter}, saved ~{report.TokensSaved:N0} tokens",
                SystemNoticeKind.Success));

            // Persist the checkpoint now, not just at the next turn.
            try
            {
                _service.SaveSession();
            }
            catch (Exception ex) when (ex is System.IO.IOException or System.UnauthorizedAccessException)
            {
                Items.Add(new SystemMessageItem(
                    $"Could not save the session: {ex.Message}", SystemNoticeKind.Warning));
            }

            RefreshStatus();
            RefreshSessionList();
        }
        catch (Exception ex)
        {
            Items.Add(new SystemMessageItem(
                $"/compact failed: {ex.GetType().Name}: {ex.Message}",
                SystemNoticeKind.Error));
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Undo()
    {
        if (_service is null) return;
        if (!_service.CanUndo)
        {
            Items.Add(new SystemMessageItem("Nothing to undo.", SystemNoticeKind.Info));
            return;
        }
        var restored = _service.Undo();
        Items.Add(new SystemMessageItem(
            restored.Count == 0 ? "Nothing to undo." : $"Reverted {restored.Count} file(s):\n" + string.Join("\n", restored),
            SystemNoticeKind.Success));
        RefreshChangedFiles();
    }

    [RelayCommand]
    private void ReloadInstructions()
    {
        if (_service is null) return;
        var report = _service.ReloadInstructions();
        Items.Add(new SystemMessageItem(report.Found
            ? $"Instructions reloaded: {report.FileCount} AGENTS.md, {report.Characters:N0} chars"
            : "No AGENTS.md found — environment block only",
            SystemNoticeKind.Success));
    }

    [RelayCommand]
    private void CancelSubagent(string? id)
    {
        if (_service is null || id is null) return;
        _service.CancelSubagent(id);
        RefreshStatus();
    }

    /// <summary>Expands or collapses a subagent row, rebuilding its transcript when opened.</summary>
    [RelayCommand]
    private void ToggleSubagent(SubagentRow? row)
    {
        if (row is null) return;
        row.IsExpanded = !row.IsExpanded;
        if (row.IsExpanded)
            row.RebuildLines();
    }

    /// <summary>
    /// Sends the row's input as a follow-up instruction while the task runs, or as resume
    /// instructions once it has finished (continuing from the persisted history).
    /// </summary>
    [RelayCommand]
    private void SubmitSubagent(SubagentRow? row)
    {
        if (_service is null || row is null) return;

        var text = row.SendInput.Trim();
        if (text.Length == 0) return;

        if (row.IsTerminal)
        {
            try
            {
                var newId = _service.ResumeSubagent(row.Id, text);
                Items.Add(new SystemMessageItem(
                    $"Resumed {row.Id} as {newId}; continuing with its history.", SystemNoticeKind.Success));
            }
            catch (InvalidOperationException ex)
            {
                Items.Add(new SystemMessageItem(ex.Message, SystemNoticeKind.Error));
            }
        }
        else if (_service.SendMessageToSubagent(row.Id, text))
        {
            Items.Add(new SystemMessageItem(
                $"Sent to {row.Id}; delivered after its current turn.", SystemNoticeKind.Info));
        }
        else
        {
            Items.Add(new SystemMessageItem(
                $"Could not send to {row.Id} (inbox full or task finished).", SystemNoticeKind.Warning));
        }

        row.SendInput = string.Empty;
        RefreshStatus();
    }

    [RelayCommand]
    private void CancelSubagentRow(SubagentRow? row)
    {
        if (_service is null || row is null) return;
        _service.CancelSubagent(row.Id);
        RefreshStatus();
    }

    [RelayCommand]
    private void KillCommand(string? id)
    {
        if (_service is null || id is null) return;
        _service.KillBackgroundCommand(id);
        RefreshStatus();
    }

    // --------------------------------------------------------------- slash

    /// <summary>
    /// Recomputes the command popup whenever the input changes: shown only while the input
    /// starts with "/" and the first token (before any space) still matches a command prefix.
    /// </summary>
    partial void OnInputTextChanged(string value)
    {
        if (_suppressSuggest) return;

        CommandSuggestions.Clear();
        SelectedCommandIndex = -1;

        if (!value.StartsWith('/'))
        {
            ShowCommandSuggestions = false;
            return;
        }

        // Only the first token is a command; once a space appears we are typing arguments.
        var spaceIndex = value.IndexOf(' ');
        if (spaceIndex >= 0)
        {
            ShowCommandSuggestions = false;
            return;
        }

        var typed = value[1..].ToLowerInvariant();
        foreach (var c in SlashCommands)
        {
            if (c.Name.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
                CommandSuggestions.Add(new Suggestion("/" + c.Name, c.Usage));
        }

        // Keep the highlight on the first match so Enter/Tab accepts without extra keys.
        SelectedCommandIndex = CommandSuggestions.Count > 0 ? 0 : -1;
        ShowCommandSuggestions = CommandSuggestions.Count > 0;
    }

    /// <summary>Accepts the highlighted suggestion (Tab/Enter in the popup).</summary>
    public void AcceptSelectedCommand()
    {
        if (!HasCommandSuggestions) return;
        var index = SelectedCommandIndex >= 0 && SelectedCommandIndex < CommandSuggestions.Count
            ? SelectedCommandIndex
            : 0;
        // Suppress the re-suggest pass so setting InputText does not immediately reopen the popup.
        _suppressSuggest = true;
        InputText = CommandSuggestions[index].Text; // no trailing space: user may still type args
        ShowCommandSuggestions = false;
        _suppressSuggest = false;
    }

    /// <summary>
    /// Moves the popup highlight. Returns true when handled so the caller can swallow the key.
    /// </summary>
    public bool MoveSelection(int delta)
    {
        if (!HasCommandSuggestions) return false;
        var count = CommandSuggestions.Count;
        var next = SelectedCommandIndex < 0 ? (delta > 0 ? 0 : count - 1) : (SelectedCommandIndex + delta) % count;
        SelectedCommandIndex = next < 0 ? count - 1 : next;
        return true;
    }

    /// <summary>Points the highlight at a specific row (mouse hover).</summary>
    public void SelectSuggestion(Suggestion? suggestion)
    {
        if (suggestion is null) return;
        var index = CommandSuggestions.IndexOf(suggestion);
        if (index >= 0) SelectedCommandIndex = index;
    }

    /// <summary>Keeps every row's IsSelected flag in sync with the highlighted index.</summary>
    partial void OnSelectedCommandIndexChanged(int value)
    {
        for (var i = 0; i < CommandSuggestions.Count; i++)
            CommandSuggestions[i].IsSelected = i == value;
    }

    [RelayCommand]
    private void AcceptCommand(Suggestion? suggestion)
    {
        if (suggestion is null) return;
        _suppressSuggest = true;
        InputText = suggestion.Text;
        ShowCommandSuggestions = false;
        _suppressSuggest = false;
    }

    private async Task RunSlashAsync(string expression)
    {
        var parts = expression.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var name = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";
        switch (name)
        {
            case "" :
            case "help":
            case "?":
                Items.Add(new SystemMessageItem(HelpText(), SystemNoticeKind.Info));
                break;
            case "clear":
            case "reset":
            case "new":
                NewSession();
                break;
            case "model":
            case "m":
                if (parts.Length > 1) SelectModel(Models.FirstOrDefault(m => m.Ref == parts[1]));
                else Items.Add(new SystemMessageItem(string.Join("\n", Models.Select(m => m.ToString())), SystemNoticeKind.Info));
                break;
            case "thinking":
            case "think":
            case "t":
                if (parts.Length > 1) SetThinking(parts[1]);
                else Items.Add(new SystemMessageItem(
                    $"Thinking: {_service?.ThinkingEffort ?? "off"}\nSupported: {string.Join(", ", ThinkingLevels)}",
                    SystemNoticeKind.Info));
                break;
            case "compact":
            case "compress":
                await CompactCoreAsync(parts.Length > 1 ? string.Join(' ', parts[1..]) : null);
                break;
            case "undo":
            case "revert":
                Undo();
                break;
            case "todo":
            case "todos":
            case "plan":
                ShowTodoStatus();
                break;
            case "agents":
            case "instructions":
                ReloadInstructions();
                break;
            case "cwd":
            case "cd":
            case "directory":
                SwitchWorkingDirectory(parts.Length > 1 ? string.Join(' ', parts[1..]) : null);
                break;
            case "config":
            case "settings":
                if (_service is not null)
                    Items.Add(new SystemMessageItem(ConfigText(), SystemNoticeKind.Info));
                SidebarOpen = true;
                break;
            case "exit":
            case "quit":
            case "q":
                CloseRequested?.Invoke();
                break;
            default:
                Items.Add(new SystemMessageItem($"Unknown command '/{name}'. Type /help.", SystemNoticeKind.Error));
                break;
        }
    }

    private string HelpText() =>
        "Commands: /help /clear /model [ref] /thinking [level] /compact [focus] /undo /todos /agents /cwd [path] /config /exit\n" +
        "Anything else is sent to the model.";

    private void SwitchWorkingDirectory(string? path)
    {
        if (_service is null) return;

        if (IsBusy)
        {
            Items.Add(new SystemMessageItem(
                "Wait for the current turn to finish before switching the working directory.",
                SystemNoticeKind.Warning));
            return;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            Items.Add(new SystemMessageItem(
                $"Working directory: {_service.WorkingDirectory}\nBase workspace: {_service.BaseWorkspace}",
                SystemNoticeKind.Info));
            return;
        }

        if (!_service.TrySwitchWorkingDirectory(path, out var error))
        {
            Items.Add(new SystemMessageItem(error ?? $"Could not switch to '{path}'.", SystemNoticeKind.Error));
            return;
        }

        var outside = !_service.Runtime.Workspace.IsWithinBase(_service.WorkingDirectory);
        Items.Add(new SystemMessageItem(
            $"Working directory: {_service.WorkingDirectory}" +
            (outside ? " (outside the base workspace - sessions still save under the base)" : ""),
            SystemNoticeKind.Success));
    }

    /// <summary>
    /// Prints the plan into the transcript. The sidebar panel already shows it, but a
    /// written-out checklist reads better in a long conversation and survives scrolling.
    /// </summary>
    private void ShowTodoStatus()
    {
        var snapshot = _service?.ReadTodos() ?? TodoSnapshot.Empty;

        if (snapshot.IsEmpty)
        {
            Items.Add(new SystemMessageItem(
                "The todo list is empty. The model fills it with TodoWrite when a task needs a plan.",
                SystemNoticeKind.Info));
            return;
        }

        var sb = new StringBuilder();
        sb.Append($"Todo list ({TodoDisplay.Summary(snapshot)}):\n");
        foreach (var item in snapshot.Items)
            sb.Append("  ").Append(TodoDisplay.Line(item)).Append('\n');

        if (snapshot.AllCompleted)
            sb.Append("All todos are completed.");
        else if (snapshot.Current is { } current)
            sb.Append($"Next: {current.Id}. {current.Content}");

        Items.Add(new SystemMessageItem(sb.ToString().TrimEnd(), SystemNoticeKind.Info));
    }

    private string ConfigText()
    {
        var s = _service!;
        var rows = s.Runtime.Credentials.Reports.Select(r => $"  {r.ProviderId}: {r.Source}");
        return $"config: {s.Runtime.ConfigLocation.Path}\n" +
               $"working dir: {s.WorkingDirectory}\n" +
               $"base dir: {s.BaseWorkspace}\n" +
               $"sessions: {s.Runtime.Store.DirectoryPath}\n" +
               $"providers:\n{string.Join("\n", rows)}";
    }

    // --------------------------------------------------------------- lists

    private void RefreshModelList()
    {
        if (_service is null) return;
        Models.Clear();
        foreach (var r in _service.ModelRefs)
        {
            var resolved = _service.Runtime.Config.ResolveModelWithProvider(r);
            Models.Add(new ModelRow(r, resolved?.Model.DisplayName ?? r, r == _service.ModelRef));
        }

        RefreshThinkingLevels();
    }

    /// <summary>
    /// Rebuilds the effort chips when the active model exposes a different set of levels,
    /// then re-marks the one matching the current setting.
    /// </summary>
    private void RefreshThinkingLevels()
    {
        var choices = _service?.Runtime.Model.ThinkingEffortChoices ?? ModelEntry.SupportedThinkingEfforts;
        var same = ThinkingLevels.Count == choices.Count;
        if (same)
            for (var i = 0; i < choices.Count; i++)
                if (!string.Equals(ThinkingLevels[i].Text, choices[i], StringComparison.OrdinalIgnoreCase))
                {
                    same = false;
                    break;
                }

        if (!same)
        {
            ThinkingLevels.Clear();
            foreach (var choice in choices)
                ThinkingLevels.Add(new ThinkingRow(choice));
        }

        UpdateThinkingActive();
    }

    private void UpdateThinkingActive()
    {
        foreach (var row in ThinkingLevels)
            row.IsActive = string.Equals(row.Text, ThinkingLabel, StringComparison.OrdinalIgnoreCase);
    }

    private void RefreshSessionList()
    {
        if (_service is null) return;
        var current = _service.Runtime.SessionId;
        Sessions.Clear();
        foreach (var info in _service.ListSessions())
            Sessions.Add(new SessionRow(info.Id, info.Title, info.MessageCount, info.UpdatedUtc, info.Id == current));
    }

    private void RefreshChangedFiles()
    {
        if (_service is null) return;
        ChangedFiles.Clear();
        foreach (var f in _service.UndoableFiles)
            ChangedFiles.Add(f);
    }

    private void RefreshStatus()
    {
        if (_service is null) return;
        var s = _service;
        ModelLabel = s.ModelDisplayName;
        ThinkingLabel = s.ThinkingEffort ?? "off";
        UpdateThinkingActive();
        var snap = s.ReadSession();
        ContextPercent = (int)Math.Round(snap.UsageRatio * 100);
        ContextLabel = $"ctx {snap.EstimatedTokens:N0}/{snap.MaxContextTokens:N0}";
        IsCompressed = snap.IsCompressed;
        WorkingDirectory = s.WorkingDirectory;

        var subs = s.ListSubagents();
        var cmds = s.ListBackgroundCommands();
        var runningSubs = subs.Count(t => t.State is SubagentState.Queued or SubagentState.Running);
        var runningCmds = cmds.Count(c => c.IsRunning);

        RefreshSubagentRows(subs);
        Commands.Clear();
        foreach (var c in cmds.Take(20))
            Commands.Add(new CommandRow(c.Id, c.State.ToString(), $"{c.ElapsedSeconds:0.#}s", c.Command));

        var parts = new List<string>();
        if (runningSubs > 0) parts.Add($"sub {runningSubs}");
        if (runningCmds > 0) parts.Add($"cmd {runningCmds}");
        HasBackground = parts.Count > 0;
        BackgroundLabel = parts.Count > 0 ? "⏳ " + string.Join(" · ", parts) : "";

        // The status timer only re-reads the plan; the panel itself is driven by the list's
        // change event, so a plan edited from /todo or a tool shows up immediately.
        var todos = s.ReadTodos();
        if (todos.Total != TodoCount || todos.AllCompleted != TodosAllCompleted)
            RenderTodos(todos);
    }

    // ------------------------------------------------------------------ todos

    /// <summary>
    /// Points the view at the current session's todo list and renders it once. Called at
    /// startup and again whenever the session is replaced (/clear, resume), because each
    /// session owns its own plan.
    /// </summary>
    private void BindTodos()
    {
        var list = _service?.Todos;

        if (!ReferenceEquals(list, _todos))
        {
            if (_todos is not null)
                _todos.Changed -= OnTodosChanged;

            _todos = list;

            if (_todos is not null)
                _todos.Changed += OnTodosChanged;
        }

        RenderTodos(list?.Snapshot ?? TodoSnapshot.Empty);
    }

    /// <summary>
    /// A todo tool (or the user, through /todo) changed the plan. The event may fire on the
    /// turn's thread, so it is marshalled like every other stream callback.
    /// </summary>
    private void OnTodosChanged(TodoSnapshot snapshot) => OnUi(() => RenderTodos(snapshot));

    /// <summary>Rebuilds the plan panel and its status-bar summary from a snapshot.</summary>
    private void RenderTodos(TodoSnapshot snapshot)
    {
        var sameShape = Todos.Count == snapshot.Items.Count;
        if (sameShape)
        {
            for (var i = 0; i < snapshot.Items.Count; i++)
            {
                if (!string.Equals(Todos[i].Id, snapshot.Items[i].Id, StringComparison.Ordinal))
                {
                    sameShape = false;
                    break;
                }
            }
        }

        // A status flip is the common case; updating in place keeps the panel from
        // flickering (and losing scroll position) on every change.
        if (sameShape)
        {
            for (var i = 0; i < snapshot.Items.Count; i++)
                Todos[i].Update(snapshot.Items[i]);
        }
        else
        {
            Todos.Clear();
            foreach (var item in snapshot.Items)
                Todos.Add(new TodoRow(item));
        }

        TodoCount = snapshot.Total;
        TodoSummary = TodoDisplay.Summary(snapshot);
        TodoPercent = snapshot.Total == 0
            ? 0
            : (int)Math.Round(100.0 * snapshot.Completed / snapshot.Total);
        TodosAllCompleted = snapshot.AllCompleted;
        TodoCurrent = snapshot.IsEmpty || snapshot.AllCompleted
            ? string.Empty
            : snapshot.Current is { } current
                ? $"Next: {current.Display}"
                : string.Empty;
    }

    // ------------------------------------------------------------------ todos

    /// <summary>
    /// Flips a row's completed state from the panel's checkbox. The change goes through the
    /// session's list, so the next turn's model sees it, and it is persisted with the
    /// session like any other plan edit.
    /// </summary>
    [RelayCommand]
    private void ToggleTodo(TodoRow? row)
    {
        if (_service is null || row is null)
            return;

        var status = row.IsCompleted ? TodoStatus.Pending : TodoStatus.Completed;

        if (!_service.Todos.TryUpdate(row.Id, status, content: null, activeForm: null, out _, out var error))
        {
            Items.Add(new SystemMessageItem(error ?? "The todo could not be updated.", SystemNoticeKind.Error));
            return;
        }

        TrySaveSessionQuietly();
    }

    /// <summary>Marks a row as the task being worked on (or back to pending).</summary>
    [RelayCommand]
    private void StartTodo(TodoRow? row)
    {
        if (_service is null || row is null)
            return;

        var status = row.IsInProgress ? TodoStatus.Pending : TodoStatus.InProgress;

        if (!_service.Todos.TryUpdate(row.Id, status, content: null, activeForm: null, out _, out var error))
        {
            Items.Add(new SystemMessageItem(error ?? "The todo could not be updated.", SystemNoticeKind.Error));
            return;
        }

        TrySaveSessionQuietly();
    }

    /// <summary>Drops a row from the plan.</summary>
    [RelayCommand]
    private void RemoveTodo(TodoRow? row)
    {
        if (_service is null || row is null)
            return;

        if (!_service.Todos.TryRemove(row.Id, out _, out var error))
        {
            Items.Add(new SystemMessageItem(error ?? "The todo could not be removed.", SystemNoticeKind.Error));
            return;
        }

        TrySaveSessionQuietly();
    }

    /// <summary>Empties the plan.</summary>
    [RelayCommand]
    private void ClearTodos()
    {
        if (_service is null || _service.Todos.Snapshot.IsEmpty)
            return;

        var before = _service.Todos.Snapshot.Total;
        _service.Todos.Clear();
        Items.Add(new SystemMessageItem($"Cleared {before} todo(s).", SystemNoticeKind.Info));
        TrySaveSessionQuietly();
    }

    /// <summary>
    /// Saves after a plan edit, so a user change is not lost if the app closes before the
    /// next turn. A failure here is only worth a log line: the change is already applied.
    /// </summary>
    private void TrySaveSessionQuietly()
    {
        if (_service is null || _service.Runtime.Session.OriginalHistory.Count == 0)
            return;

        try
        {
            _service.SaveSession();
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.UnauthorizedAccessException)
        {
            Log.Warning("gui", $"Could not save the session after a todo change: {ex.Message}");
        }
    }

    /// <summary>
    /// Reconciles the sidebar rows with the tracked tasks: update live fields, drop rows
    /// whose task was pruned, and add any task that has no row yet (e.g. one created
    /// before the window opened).
    /// </summary>
    private void RefreshSubagentRows(IReadOnlyList<SubagentTask> tasks)
    {
        var tracked = new HashSet<string>(tasks.Select(t => t.Id));

        // Drop rows for tasks the manager no longer tracks.
        foreach (var id in _subagentRows.Keys.ToList())
        {
            if (tracked.Contains(id))
                continue;

            if (_subagentRows.TryGetValue(id, out var stale))
                Subagents.Remove(stale);
            _subagentRows.Remove(id);
            UnsubscribeSubagentLive(id);
        }

        // Update existing rows; add rows for tasks that appeared without a start event.
        foreach (var t in tasks.Take(20))
        {
            if (_subagentRows.TryGetValue(t.Id, out var row))
            {
                row.UpdateLive();
                if (row.IsExpanded)
                    row.RebuildLines();
            }
            else
            {
                var fresh = new SubagentRow(t);
                _subagentRows[t.Id] = fresh;

                // A task discovered here may already be finished (e.g. it completed
                // before this timer tick). Its terminal event will never fire, so
                // subscribing would leak the handler until the row is trimmed.
                if (!t.IsTerminal)
                    SubscribeSubagentLive(t);

                Subagents.Insert(0, fresh);
            }
        }

        TrimSubagentRows();
    }

    /// <summary>Keeps at most 20 rows; the oldest (last) are removed and unsubscribed.</summary>
    private void TrimSubagentRows()
    {
        while (Subagents.Count > 20)
        {
            var last = Subagents[Subagents.Count - 1];
            Subagents.RemoveAt(Subagents.Count - 1);
            _subagentRows.Remove(last.Id);
            UnsubscribeSubagentLive(last.Id);
        }
    }

    // --------------------------------------------------------------- theme

    [RelayCommand]
    private void ToggleSidebar() => SidebarOpen = !SidebarOpen;

    /// <summary>Drops an example prompt from the welcome screen into the composer.</summary>
    [RelayCommand]
    private void UsePrompt(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return;
        InputText = prompt;
        FocusComposerRequested?.Invoke();
    }

    [RelayCommand]
    private void ToggleTheme() => IsDark = !IsDark;

    public string ThemeLabel => IsDark ? "☾ Dark" : "☀ Light";

    partial void OnIsDarkChanged(bool value)
    {
        OnPropertyChanged(nameof(ThemeLabel));
        ThemeChanged?.Invoke(value);
    }

    // --------------------------------------------------------------- view hooks

    public event Action? ScrollToEndRequested;
    public event Action? FocusComposerRequested;
    public event Action<bool>? ThemeChanged;
    public event Action? CloseRequested;

    public void Dispose()
    {
        _disposed = true;
        CloseApproval(CommandApprovalResult.Deny("The application is closing."));
        CloseQuestions(FailedQuestion("The application is closing."));
        _flushTimer?.Stop();
        _statusTimer?.Stop();
        _busySpinner?.Stop();
        FinishRetryCountdown();

        foreach (var id in _subagentLiveHandlers.Keys.ToList())
            UnsubscribeSubagentLive(id);

        if (_todos is not null)
        {
            _todos.Changed -= OnTodosChanged;
            _todos = null;
        }

        _service?.Dispose();
    }
}

// Display wrappers keep the XAML bindings simple and stable.
public sealed record SessionRow(string Id, string Title, int Messages, DateTime UpdatedUtc, bool IsActive)
{
    public string RelativeTime => RelativeFormat(UpdatedUtc);
    public override string ToString() => $"{Title} ({Messages})";

    private static string RelativeFormat(DateTime utc)
    {
        var span = DateTime.UtcNow - utc;
        if (span.TotalMinutes < 1) return "just now";
        if (span.TotalHours < 1) return $"{span.TotalMinutes:0}m ago";
        if (span.TotalDays < 1) return $"{span.TotalHours:0}h ago";
        if (span.TotalDays < 7) return $"{span.TotalDays:0}d ago";
        return utc.ToLocalTime().ToString("yyyy-MM-dd");
    }
}

public sealed record ModelRow(string Ref, string Display, bool IsActive)
{
    public override string ToString() => IsActive ? $"● {Display} ({Ref})" : $"   {Display} ({Ref})";
}

/// <summary>One thinking-effort chip: its label plus whether it is the active level.</summary>
public sealed partial class ThinkingRow : ObservableObject
{
    public ThinkingRow(string text) => Text = text;

    public string Text { get; }

    [ObservableProperty]
    private bool _isActive;
}

/// <summary>
/// A live sidebar row for one background subagent task. Fields update from the task's
/// live event stream and the 1s status timer; expanding it reveals the run transcript
/// and a box to send follow-up instructions (or resume when finished).
/// </summary>
public sealed partial class SubagentRow : ObservableObject
{
    private readonly SubagentTask _task;

    public SubagentRow(SubagentTask task)
    {
        _task = task;
        Id = task.Id;
        Agent = task.Definition.Name;
        TaskDescription = task.TaskDescription;
        UpdateLive();
    }

    public string Id { get; }
    public string Agent { get; }
    public string TaskDescription { get; }
    public SubagentTask Task => _task;

    [ObservableProperty] private string _stateText = "";
    [ObservableProperty] private string _elapsedText = "";
    [ObservableProperty] private string _activityText = "";
    [ObservableProperty] private string _turnsText = "";
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SubmitLabel))]
    private bool _isTerminal;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private string _sendInput = "";

    public ObservableCollection<SubagentLine> Lines { get; } = new();

    /// <summary>Button label: steer while running, resume once finished.</summary>
    public string SubmitLabel => IsTerminal ? "Resume" : "Send";

    /// <summary>Pulls the task's current state into the bound properties.</summary>
    public void UpdateLive()
    {
        StateText = _task.State.ToString();
        ElapsedText = $"{_task.Elapsed.TotalSeconds:0.#}s";
        ActivityText = _task.Activity ?? string.Empty;
        TurnsText = _task.Definition.MaxTurns > 0
            ? $"{_task.TurnsUsed}/{_task.Definition.MaxTurns}"
            : _task.TurnsUsed.ToString();
        IsRunning = _task.State is SubagentState.Queued or SubagentState.Running;
        IsTerminal = _task.IsTerminal;
    }

    /// <summary>
    /// Rebuilds the visible transcript lines from the task's display transcript, keeping
    /// only the most recent <paramref name="max"/> entries.
    /// </summary>
    public void RebuildLines(int max = 80)
    {
        _task.FlushTranscript();
        var transcript = _task.Transcript;
        var start = Math.Max(0, transcript.Count - max);

        Lines.Clear();
        for (var i = start; i < transcript.Count; i++)
            Lines.Add(ToLine(transcript[i]));
    }

    private static SubagentLine ToLine(TranscriptEvent ev)
    {
        var text = ev.Text.Replace("\r", string.Empty);
        return ev.Kind switch
        {
            TranscriptEventKind.ToolCall => new SubagentLine("tool_call", $"→ {ev.ToolName}: {Collapse(ev.Text)}"),
            TranscriptEventKind.ToolResult => new SubagentLine("tool_result", $"← {ev.ToolName}: {Collapse(ev.Summary ?? ev.Text)}"),
            TranscriptEventKind.Thinking => new SubagentLine("thinking", Collapse(ev.Text)),
            TranscriptEventKind.User => new SubagentLine("user", Collapse(ev.Text)),
            TranscriptEventKind.System => new SubagentLine("system", Collapse(ev.Text)),
            _ => new SubagentLine("assistant", ev.Text),
        };
    }

    private static string Collapse(string value)
    {
        var flat = value.Replace("\n", " ").Trim();
        return flat.Length > 200 ? flat[..199] + "…" : flat;
    }
}

/// <summary>One rendered line inside an expanded subagent row.</summary>
/// <param name="Kind">user / assistant / thinking / tool_call / tool_result / system.</param>
/// <param name="Text">Line content.</param>
public sealed record SubagentLine(string Kind, string Text);

public sealed record CommandRow(string Id, string State, string Elapsed, string Command)
{
    public override string ToString() => $"{Command} · {State} · {Elapsed}";
}

/// <summary>
/// One row of the plan panel. Kept mutable so a status change updates the existing row
/// instead of rebuilding the list, and so the checkbox in the view has something to set.
/// </summary>
public sealed partial class TodoRow : ObservableObject
{
    public TodoRow(TodoItem item)
    {
        Id = item.Id;
        _content = item.Content;
        Update(item);
    }

    public string Id { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCompleted))]
    [NotifyPropertyChangedFor(nameof(IsInProgress))]
    [NotifyPropertyChangedFor(nameof(IsPending))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(Glyph))]
    [NotifyPropertyChangedFor(nameof(Icon))]
    [NotifyPropertyChangedFor(nameof(Display))]
    private TodoStatus _status;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Display))]
    private string _content;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Display))]
    private string? _activeForm;

    /// <summary>Present-continuous wording, falling back to the task itself.</summary>
    public string Display => Status == TodoStatus.InProgress && !string.IsNullOrWhiteSpace(ActiveForm)
        ? ActiveForm!
        : Content;

    public bool IsCompleted => Status == TodoStatus.Completed;

    public bool IsInProgress => Status == TodoStatus.InProgress;

    public bool IsPending => Status == TodoStatus.Pending;

    /// <summary>Marker matching the console transcript.</summary>
    public string Glyph => TodoDisplay.Glyph(Status);

    /// <summary>Friendly marker for the panel (the console keeps the ASCII one).</summary>
    public string Icon => Status switch
    {
        TodoStatus.Completed => "☑",
        TodoStatus.InProgress => "◐",
        _ => "☐",
    };

    public string StatusText => Status switch
    {
        TodoStatus.Completed => "completed",
        TodoStatus.InProgress => "in progress",
        _ => "pending",
    };

    /// <summary>Pulls a new state into the bound properties.</summary>
    public void Update(TodoItem item)
    {
        Content = item.Content;
        ActiveForm = item.ActiveForm;
        Status = item.Status;
    }
}
