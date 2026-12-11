using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Core.Subagents;
using Altlas.Gui.Models;
using Altlas.Gui.Services;
using Altlas.Host;
using Avalonia.Threading;
using Microsoft.Extensions.AI;

namespace Altlas.Gui.ViewModels;

public partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly AgentSessionService? _service;

    private ThinkingItem? _currentThinking;
    private AssistantMessageItem? _currentAssistant;
    private readonly Queue<ToolCallItem> _runningTools = new();
    private readonly object _streamGate = new();
    private DispatcherTimer? _flushTimer;
    private DispatcherTimer? _statusTimer;

    // Completed subagent results waiting to be injected into the main conversation.
    // Delivery starts a new turn, so it is deferred while a turn is already running.
    private readonly ConcurrentQueue<SubagentTask> _pendingSubagentResults = new();
    private bool _deliveringSubagentResults;

    public ChatItemCollection Items { get; } = new();
    public ObservableCollection<SessionRow> Sessions { get; } = new();
    public ObservableCollection<ModelRow> Models { get; } = new();
    public ObservableCollection<SubagentRow> Subagents { get; } = new();
    public ObservableCollection<CommandRow> Commands { get; } = new();
    public ObservableCollection<string> ChangedFiles { get; } = new();

    [ObservableProperty]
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
        new("agents", "", "Reload instructions from AGENTS.md"),
        new("config", "", "Show the active configuration"),
        new("exit", "", "Exit Altlas (alias: quit)"),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendAsync))]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isBusy;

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

    public bool CanSendAsync => !IsBusy && !string.IsNullOrWhiteSpace(InputText);
    public bool IsIdle => !IsBusy;

    /// <summary>Effort levels offered by the active model (falls back to the built-in list).</summary>
    public IReadOnlyList<string> ThinkingLevels =>
        _service?.Runtime.Model.ThinkingEffortChoices ?? ModelEntry.SupportedThinkingEfforts;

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
            var runtime = new AgentRuntime(config, location, credentials, workingDirectory);
            var service = new AgentSessionService(runtime);
            var vm = new MainViewModel(service);
            vm.Initialize();
            return vm;
        }
        catch (Exception ex)
        {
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
        s.TurnStarted += OnTurnStarted;
        s.TurnEnded += OnTurnEnded;

        // Streaming commit: batch draft -> bound property ~25x/s so long answers stay smooth.
        _flushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _flushTimer.Tick += (_, _) => FlushStreaming();
        _flushTimer.Start();

        // Status refresh: background work and context usage change without a turn.
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
        _statusTimer.Tick += (_, _) => RefreshStatus();
        _statusTimer.Start();

        RefreshModelList();
        RefreshSessionList();
        RefreshStatus();

        var report = AgentsMdLoader.LoadReport(s.WorkingDirectory);
        Items.Add(new SystemMessageItem(
            $"Altlas ready · {s.ModelDisplayName} ({s.ModelRef}) · " +
            (report.Found ? $"{report.FileCount} AGENTS.md" : "no AGENTS.md"),
            SystemNoticeKind.Info));
    }

    // --------------------------------------------------------------- streaming

    private static void OnUi(Action a)
    {
        if (Dispatcher.UIThread.CheckAccess()) a();
        else Dispatcher.UIThread.Post(a);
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

        _pendingSubagentResults.Enqueue(task);
        RefreshStatus();
        _ = DeliverPendingSubagentResultsAsync();
    });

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
            var delivered = new List<SubagentTask>();
            while (_pendingSubagentResults.TryDequeue(out var task))
                delivered.Add(task);

            if (delivered.Count == 0)
                return;

            var message = SubagentNotifications.BuildMessage(delivered);
            await _service.RunTurnAsync(message, isNotification: true);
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
            await RunSlashAsync(text[1..]);
            return;
        }

        InputText = string.Empty;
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

    [RelayCommand]
    private void NewSession()
    {
        _service?.NewSession();
        Items.Clear();
        ChangedFiles.Clear();
        _currentThinking = null;
        _currentAssistant = null;
        Items.Add(new SystemMessageItem("Started a new session.", SystemNoticeKind.Success));
        RefreshSessionList();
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
        _currentThinking = null;
        _currentAssistant = null;
        LoadSession(_service.Runtime.Session);

        Items.Add(new SystemMessageItem($"Resumed {row.Id} · {_service.Runtime.Session.OriginalHistory.Count} message(s).",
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
                    Items.Add(new AssistantMessageItem { Markdown = ev.Text });
                    break;

                case TranscriptEventKind.Thinking:
                {
                    var thinking = new ThinkingItem { Text = ev.Text };
                    thinking.Finish();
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
                Items.Add(new AssistantMessageItem { Markdown = text });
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
            case "agents":
            case "instructions":
                ReloadInstructions();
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
        "Commands: /help /clear /model [ref] /thinking [level] /compact [focus] /undo /agents /config /exit\n" +
        "Anything else is sent to the model.";

    private string ConfigText()
    {
        var s = _service!;
        var rows = s.Runtime.Credentials.Reports.Select(r => $"  {r.ProviderId}: {r.Source}");
        return $"config: {s.Runtime.ConfigLocation.Path}\n" +
               $"working dir: {s.WorkingDirectory}\n" +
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
        var snap = s.ReadSession();
        ContextPercent = (int)Math.Round(snap.UsageRatio * 100);
        ContextLabel = $"ctx {snap.EstimatedTokens:N0}/{snap.MaxContextTokens:N0}";
        IsCompressed = snap.IsCompressed;
        WorkingDirectory = s.WorkingDirectory;

        var subs = s.ListSubagents();
        var cmds = s.ListBackgroundCommands();
        var runningSubs = subs.Count(t => t.State is SubagentState.Queued or SubagentState.Running);
        var runningCmds = cmds.Count(c => c.IsRunning);

        Subagents.Clear();
        foreach (var t in subs.Take(20))
            Subagents.Add(new SubagentRow(t.Id, t.Definition.Name, t.State.ToString(),
                $"{t.Elapsed.TotalSeconds:0.#}s", t.TaskDescription));
        Commands.Clear();
        foreach (var c in cmds.Take(20))
            Commands.Add(new CommandRow(c.Id, c.State.ToString(), $"{c.ElapsedSeconds:0.#}s", c.Command));

        var parts = new List<string>();
        if (runningSubs > 0) parts.Add($"sub {runningSubs}");
        if (runningCmds > 0) parts.Add($"cmd {runningCmds}");
        HasBackground = parts.Count > 0;
        BackgroundLabel = parts.Count > 0 ? "⏳ " + string.Join(" · ", parts) : "";
    }

    // --------------------------------------------------------------- theme

    [RelayCommand]
    private void ToggleSidebar() => SidebarOpen = !SidebarOpen;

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
    public event Action<bool>? ThemeChanged;
    public event Action? CloseRequested;

    public void Dispose()
    {
        _flushTimer?.Stop();
        _statusTimer?.Stop();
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

public sealed record SubagentRow(string Id, string Agent, string State, string Elapsed, string Task)
{
    public override string ToString() => $"{Agent} · {State} · {Elapsed}";
}

public sealed record CommandRow(string Id, string State, string Elapsed, string Command)
{
    public override string ToString() => $"{Command} · {State} · {Elapsed}";
}
