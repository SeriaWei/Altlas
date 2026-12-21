using Altlas.Core;
using System.Text;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Altlas.Ui;

/// <summary>
/// Terminal renderer built on Spectre.Console.
///
/// Static output (banner, rules, tables) goes through Spectre's layout pipeline; the
/// streaming paths (reasoning, answer text, tool lines) write directly so chunks appear
/// immediately. A background idle spinner gives feedback while a tool is running, and
/// is suppressed entirely when the console is redirected. The spinner only appears
/// while a tool runs (reasoning streams text, which is feedback enough) and only
/// ever draws over an empty line, so it never clobbers streaming text.
/// </summary>
public sealed class SpectreRenderer : IRenderer
{
    private static readonly string[] SpinnerFrames = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"];
    private static readonly string[] SpinnerFramesAscii = ["|", "/", "-", "\\"];

    private static string PlainText(string value) => value;

    private const int IdleThresholdMs = 350;
    private const int SpinnerTickMs = 90;

    private readonly object _gate = new();
    private readonly TextWriter _raw;
    private readonly TrackingWriter _out;
    private readonly IAnsiConsole _console;
    private readonly MarkdownStreamRenderer _markdown;
    private readonly MarkdownStreamRenderer _thinkingMarkdown;
    private readonly string[] _frames;
    private readonly TimeProvider _time;

    private CancellationTokenSource? _spinnerCts;
    private Task? _spinnerTask;
    private string? _spinnerLabel;
    private bool _spinnerVisible;
    private DateTime _lastActivityUtc = DateTime.UtcNow;

    private ITimer? _rateLimitTimer;
    private RateLimitRetryInfo? _rateLimitInfo;
    private DateTimeOffset _rateLimitDeadline;
    private int _rateLimitLastShown = -1;
    private bool _rateLimitLineOpen;

    /// <summary>
    /// Visible width of the rate-limit line, tracked in physical cells. Console cells, not
    /// string length: the ⚠ glyph is one cell, while an SGR escape sequence is zero.
    /// </summary>
    private int _rateLimitColumn;

    /// <summary>True while the live tool-progress line is open (no newline yet).</summary>
    private bool _toolProgressOpen;

    /// <summary>Last text drawn on the live tool-progress line, to skip identical redraws.</summary>
    private string? _toolProgressText;

    /// <summary>Call whose live progress counter is on screen.</summary>
    private string? _progressCallId;

    /// <summary>Calls whose call line live progress already printed.</summary>
    private readonly HashSet<string> _progressHeaders = new(StringComparer.Ordinal);

    /// <summary>
    /// Call lines printed ahead of the invocation, waiting for the matching
    /// <see cref="ToolCall"/> so the same line is not printed twice.
    /// </summary>
    private readonly List<(string ToolName, string Subject)> _announcedCalls = new();

    private bool _thinkingActive;
    private bool _answerActive;
    private bool _disposed;
    private int _promptDepth;
    private string? _savedSpinnerLabel;

    /// <param name="timeProvider">
    /// Clock and timer source for the rate-limit countdown; defaults to the system clock.
    /// Tests pass a manual clock so the countdown ticks are deterministic.
    /// </param>
    public SpectreRenderer(
        ConsoleCapabilities? capabilities = null,
        TextWriter? output = null,
        TimeProvider? timeProvider = null)
    {
        Capabilities = capabilities ?? ConsoleCapabilities.Detect();
        Theme = new Theme(Capabilities);
        _raw = output ?? Console.Out;
        _out = new TrackingWriter(_raw);
        _frames = Capabilities.Unicode ? SpinnerFrames : SpinnerFramesAscii;
        _time = timeProvider ?? TimeProvider.System;

        _console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(_out),
        });

        // Answer text renders in full colour; reasoning renders the same Markdown dimmed, so
        // the block still reads as an aside while lists and code inside it stay legible.
        var markdownWidth = Capabilities.Width;
        _markdown = new MarkdownStreamRenderer(
            _out, Theme, Capabilities.Ansi, markdownWidth, live: true, height: Capabilities.Height);
        _thinkingMarkdown = new MarkdownStreamRenderer(
            _out, Theme, Capabilities.Ansi, markdownWidth, dim: true, live: true,
            height: Capabilities.Height);
    }

    public ConsoleCapabilities Capabilities { get; }

    public Theme Theme { get; }

    public bool Interactive => Capabilities.Interactive;

    // ---------------------------------------------------------------- layout

    public void Banner(BannerInfo info)
    {
        var lines = new List<string>
        {
            $"[bold]Model[/]      {MarkupEscape(info.ModelRef)}",
            $"[bold]Thinking[/]   {MarkupEscape(info.Thinking)}",
            $"[bold]Working dir[/] {MarkupEscape(info.WorkingDirectory)}",
            $"[bold]Config[/]     {MarkupEscape(info.ConfigPath)}",
        };

        var panel = new Panel(new Rows(lines.Select(line => (IRenderable)new Markup(line))))
        {
            Header = new PanelHeader($"{Theme.Accent}{MarkupEscape(info.Title)} {MarkupEscape(info.Version)}"),
            Border = BoxBorder.Rounded,
            Padding = new Padding(1, 0, 1, 0),
            Expand = false,
        };

        SafeWrite(() => _console.Write(panel));
        WriteLineSpinnerSafe(string.Empty);
        var hint = "Type /help for commands. Ctrl+P switches model; ESC interrupts a turn; Ctrl+C exits.";
        WriteLineSpinnerSafe(Capabilities.Ansi ? Ansi.Gray(hint) : hint);
        _out.Flush();
    }

    public void Rule(string title)
    {
        Activity();
        SafeWrite(() => _console.Write(new Rule(MarkupEscape(title)) { Border = BoxBorder.Rounded }));
    }

    public void Table(string? title, IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows)
    {
        Activity();

        SafeWrite(() =>
        {
            var table = new Table
            {
                Border = TableBorder.Rounded,
                Expand = false,
            };

            if (!string.IsNullOrEmpty(title))
                table.Title = new TableTitle(title);

            foreach (var header in headers)
                table.AddColumn(new TableColumn(MarkupEscape(header)));

            foreach (var row in rows)
                table.AddRow(row.Select(cell => (IRenderable)new Markup(MarkupEscape(cell ?? string.Empty))).ToArray());

            _console.Write(table);
        });
    }

    // -------------------------------------------------------- turn lifecycle

    public void TurnStarted()
    {
        lock (_gate)
        {
            // Live-progress bookkeeping is per turn: a call line announced by the previous
            // turn must never swallow the next turn's invocation.
            _announcedCalls.Clear();
            _progressHeaders.Clear();
            _progressCallId = null;

            _lastActivityUtc = DateTime.UtcNow;
            EnsureSpinner();
        }
    }

    public void TurnEnded()
    {
        lock (_gate)
        {
            _spinnerLabel = null;
            FinalizeToolProgressLocked();
            ClearSpinnerLocked();
        }

        StopSpinner();

        Flush();
    }

    public IDisposable BeginPrompt()
    {
        lock (_gate)
        {
            if (_promptDepth == 0)
            {
                _savedSpinnerLabel = _spinnerLabel;
                _spinnerLabel = null;
                ClearSpinnerLocked();
                FinalizeRateLimitLocked();
                FinalizeToolProgressLocked();
                _lastActivityUtc = DateTime.UtcNow;
            }

            _promptDepth++;
        }

        return new PromptScope(this);
    }

    private void EndPrompt()
    {
        lock (_gate)
        {
            if (_promptDepth <= 0)
                return;

            _promptDepth--;
            if (_promptDepth == 0)
            {
                _spinnerLabel = _savedSpinnerLabel;
                _savedSpinnerLabel = null;
                _lastActivityUtc = DateTime.UtcNow;
            }
        }
    }

    private sealed class PromptScope : IDisposable
    {
        private SpectreRenderer? _owner;

        public PromptScope(SpectreRenderer owner) => _owner = owner;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.EndPrompt();
        }
    }

    public void ThinkingStarted()
    {
        Activity();

        if (_thinkingActive)
            return;

        _thinkingActive = true;
        WriteIndent();
        WriteLineSpinnerSafe(Capabilities.Ansi ? Ansi.Cyan(Theme.ThinkingOpen) : Theme.ThinkingOpen);
    }

    public void ThinkingChunk(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
            return;

        if (!_thinkingActive)
            ThinkingStarted();

        // Reasoning arrives in small deltas and is Markdown like the answer; it renders
        // through a dimmed renderer so the block still reads as an aside.
        WriteSpinnerSafe(() => _thinkingMarkdown.Write(chunk));
        _out.Flush();
    }

    public void ThinkingEnded()
    {
        if (!_thinkingActive)
            return;

        _thinkingActive = false;

        // Flush before the closing line so a buffered table or an unterminated code block
        // cannot land below the "end thinking" marker.
        WriteSpinnerSafe(() => _thinkingMarkdown.Flush());
        WriteLineSpinnerSafe(string.Empty);
        WriteIndent();
        WriteLineSpinnerSafe(Capabilities.Ansi ? Ansi.Cyan(Theme.ThinkingClose) : Theme.ThinkingClose);
    }

    public void AnswerChunk(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
            return;

        ThinkingEnded();
        Activity(label: null);

        if (!_answerActive)
        {
            _answerActive = true;
            WriteLineSpinnerSafe(string.Empty);
        }

        WriteSpinnerSafe(() => _markdown.Write(chunk));
        _out.Flush();
    }

    public void AnswerEnded()
    {
        if (!_answerActive)
            return;

        _answerActive = false;
        WriteSpinnerSafe(() => _markdown.Flush());
        WriteLineSpinnerSafe(string.Empty);
        _out.Flush();
    }

    // ------------------------------------------------------------------ tools

    public void ToolProgress(ToolProgressInfo progress)
    {
        // A redrawing counter only makes sense on a real ANSI terminal; redirected output
        // and plain consoles keep the ordinary one-line tool call that follows.
        if (!Capabilities.Ansi || !Capabilities.Interactive)
            return;

        lock (_gate)
        {
            if (_disposed)
                return;

            // The idle spinner and the rate-limit countdown own the same row; close them
            // first so the counter line can never be drawn over.
            FinalizeRateLimitLocked();
            ClearSpinnerLocked();
            _spinnerLabel = null;

            var callId = progress.CallId ?? $"{progress.ToolName}:{progress.Subject ?? string.Empty}";

            // A sample for another call ends the counter of the one on screen; the new call
            // gets its own call line (once) and its own counter underneath.
            if (_toolProgressOpen && !string.Equals(callId, _progressCallId, StringComparison.Ordinal))
                FinalizeToolProgressLocked();

            if (!_progressHeaders.Contains(callId))
            {
                // The call line is printed as soon as the call's subject is known, so the counter
                // below it always belongs to a named call. Without a subject there is nothing to
                // announce here: the ordinary call line prints once the tool actually runs.
                if (progress.Subject is not { Length: > 0 })
                    return;

                FlushTextLocked();
                EnsureLineStartLocked();

                WriteToolLineLocked(progress.ToolName, progress.Subject);
                _progressHeaders.Add(callId);
                _announcedCalls.Add((progress.ToolName, progress.Subject));
            }

            _progressCallId = callId;

            DrawLineCountLocked(progress.Count, progress.Unit);

            if (progress.Completed)
            {
                FinalizeToolProgressLocked();

                // The call is over, so its header is no longer waiting to be matched. The
                // streamed key alone is not unique across responses (every Chat Completions
                // request numbers its calls from 0), so keeping it would make the next call
                // print its counter with no header above it.
                _progressHeaders.Remove(callId);
                _progressCallId = null;
            }
        }
    }

    /// <summary>
    /// Redraws the progress counter under the call line. One row only, so the number visibly
    /// grows instead of the transcript filling with partial counts.
    /// </summary>
    private void DrawLineCountLocked(int count, ToolProgressUnit unit)
    {
        var text = FormatProgressCount(count, unit);

        if (_toolProgressOpen && string.Equals(text, _toolProgressText, StringComparison.Ordinal))
            return;

        var styled = Capabilities.Ansi ? Ansi.Gray(text) : text;

        var line = new StringBuilder(styled.Length + 40);
        line.Append(Ansi.SynchronizedUpdateBegin);
        if (_toolProgressOpen)
            line.Append('\r');
        line.Append("  ").Append(styled)
            .Append(Ansi.ClearToEndOfLine)
            .Append(Ansi.SynchronizedUpdateEnd);

        _out.Write(line.ToString());
        _out.Flush();
        _toolProgressOpen = true;
        _toolProgressText = text;
    }

    private string FormatProgressCount(int count, ToolProgressUnit unit)
    {
        if (count <= 0)
            return Theme.Ellipsis;

        return unit switch
        {
            ToolProgressUnit.Chars => $"{count} chars",
            _ => $"{count} line{(count == 1 ? string.Empty : "s")}",
        };
    }

    /// <summary>Flushes buffered reasoning/answer text so a tool line starts clean.</summary>
    private void FlushTextLocked()
    {
        if (_thinkingActive)
            _thinkingMarkdown.Flush();

        if (_answerActive)
            _markdown.Flush();
    }

    /// <summary>Moves to a fresh row when a partial line is still open.</summary>
    private void EnsureLineStartLocked()
    {
        if (!_out.AtLineStart)
            _out.WriteLine();
    }

    /// <summary>
    /// Writes one tool call line: <c>  → ToolName arguments</c>. Shared by the live progress
    /// header and the real invocation so both look identical.
    /// </summary>
    private void WriteToolLineLocked(string toolName, string argumentSummary)
    {
        var arrow = Capabilities.Ansi ? Ansi.BoldCyan(Theme.ToolArrow.TrimEnd()) : Theme.ToolArrow.TrimEnd();
        var name = Capabilities.Ansi ? Ansi.Bold(toolName) : toolName;
        var args = Capabilities.Ansi ? Ansi.Gray(argumentSummary) : argumentSummary;

        _out.Write("  ");
        _out.Write($"{arrow} {name}");
        if (!string.IsNullOrEmpty(args))
            _out.Write($" {args}");
        _out.WriteLine();
        _out.Flush();
    }

    public void ToolCall(string toolName, string argumentSummary)
    {
        ThinkingEnded();
        Activity(label: $"Running {toolName}");

        lock (_gate)
        {
            if (_disposed)
                return;

            // Live progress may already have printed this very call, counter included; the
            // invocation must not print a second identical line for it.
            if (ConsumeAnnouncedCallLocked(toolName, argumentSummary))
                return;
        }

        WriteSpinnerSafe(() => WriteToolLineLocked(toolName, argumentSummary));
    }

    /// <summary>
    /// Matches a call against the headers live progress printed, consuming one when it is
    /// the same invocation. Compared by tool and path, since the display summary is the
    /// path the tool's own formatting renders.
    /// </summary>
    private bool ConsumeAnnouncedCallLocked(string toolName, string argumentSummary)
    {
        for (var i = 0; i < _announcedCalls.Count; i++)
        {
            var (name, subject) = _announcedCalls[i];
            if (!string.Equals(name, toolName, StringComparison.Ordinal))
                continue;

            if (!SamePath(subject, argumentSummary))
                continue;

            _announcedCalls.RemoveAt(i);
            return true;
        }

        return false;
    }

    private static bool SamePath(string announced, string summary)
    {
        var left = NormalizeSubject(announced);
        var right = NormalizeSubject(summary);

        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase))
            return true;

        return left.EndsWith("/" + right, StringComparison.OrdinalIgnoreCase) ||
               right.EndsWith("/" + left, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeSubject(string subject)
    {
        var text = subject.Replace('\\', '/').Trim();

        // A tool may append a detail to its own call line: "(all)" for a replace-all edit,
        // "(179 lines)" for a write. The live header carries the bare path, so the detail is
        // not part of the identity.
        var detail = text.LastIndexOf(" (", StringComparison.Ordinal);
        if (detail > 0 && text.EndsWith(')'))
            text = text[..detail].TrimEnd();

        return text;
    }

    public void ToolResult(string toolName, string summary, TimeSpan elapsed, ToolOutcome outcome)
    {
        Activity();

        WriteIndent();

        WriteSpinnerSafe(() =>
        {
            // The tool is done; drop the label so the spinner stays hidden while the
            // model reasons about the result.
            _spinnerLabel = null;

            string icon;
            Func<string, string> paint;
            if (outcome == ToolOutcome.Success)
            {
                icon = Theme.ResultOk.TrimEnd();
                paint = Capabilities.Ansi ? Ansi.BoldGreen : PlainText;
            }
            else
            {
                icon = Theme.ResultFail.TrimEnd();
                paint = Capabilities.Ansi ? Ansi.BoldRed : PlainText;
            }

            _out.Write(paint(icon));
            _out.Write(' ');

            var body = string.IsNullOrEmpty(summary) ? toolName : $"{toolName}: {summary}";
            _out.Write(Capabilities.Ansi ? Ansi.Dim(body) : body);

            if (elapsed.TotalMilliseconds >= 1)
            {
                var timing = $"({FormatElapsed(elapsed)})";
                _out.Write(' ');
                _out.Write(Capabilities.Ansi ? Ansi.Gray(timing) : timing);
            }

            _out.WriteLine();
        });
    }

    // --------------------------------------------------------------- messages

    public void TodoList(TodoSnapshot todos, bool detailed)
    {
        // A quiet refresh only speaks when the plan is finished; the per-prompt indicator
        // already shows the progress of everything else.
        if (!detailed && !todos.AllCompleted)
            return;

        ThinkingEnded();
        Activity();
        WriteIndent();

        WriteSpinnerSafe(() =>
        {
            _spinnerLabel = null;

            Func<string, string> title = Capabilities.Ansi ? Ansi.BoldCyan : PlainText;

            if (todos.IsEmpty)
            {
                _out.WriteLine($"{title("Todo list cleared")}");
                return;
            }

            _out.WriteLine($"{title($"Todo list ({TodoDisplay.Summary(todos)})")}");

            // The same markers the model sees in the tool result, so the transcript and the
            // checklist it reasons about cannot drift apart on an ASCII console.
            foreach (var item in todos.Items)
            {
                var line = $"  {TodoDisplay.Line(item)}";

                _out.WriteLine(item.Status switch
                {
                    TodoStatus.Completed => Capabilities.Ansi ? Ansi.Dim(line) : line,
                    TodoStatus.InProgress => Capabilities.Ansi ? Ansi.BoldYellow(line) : line,
                    _ => Capabilities.Ansi ? Ansi.Gray(line) : line,
                });
            }
        });
    }

    public void Info(string message) => Emit(message, Theme.Accent.TrimEnd(), Capabilities.Ansi ? Ansi.Cyan : PlainText);

    public void Success(string message) => Emit(message, Theme.ResultOk.TrimEnd(), Capabilities.Ansi ? Ansi.BoldGreen : PlainText);

    public void Warn(string message) => Emit(message, Theme.ResultWarn.TrimEnd(), Capabilities.Ansi ? Ansi.BoldYellow : PlainText);

    public void RateLimitRetry(RateLimitRetryInfo info)
    {
        // No ANSI (redirected output, plain console): a redrawing line would corrupt the
        // log, so show the static notice instead.
        if (!Capabilities.Ansi || !Capabilities.Interactive)
        {
            Warn(info.ToNotice());
            return;
        }

        lock (_gate)
        {
            if (_disposed)
                return;

            FinalizeRateLimitLocked();

            // The idle spinner would draw over this line; stay quiet until the wait ends.
            _spinnerLabel = null;

            _rateLimitLineOpen = true;
            _rateLimitColumn = 0;
            WriteRateLimitLocked(info, null);
            StartRateLimitCountdown(info);
        }
    }

    public void Error(string message) => Emit(message, Theme.ResultFail.TrimEnd(), Capabilities.Ansi ? Ansi.BoldRed : PlainText);

    public void Write(string text)
    {
        Activity();
        WriteSpinnerSafe(text);
    }

    public void WriteLine(string text = "")
    {
        Activity();
        WriteLineSpinnerSafe(text);
    }

    public void Flush() => _out.Flush();

    // -------------------------------------------------------------- internals

    private void Emit(string message, string icon, Func<string, string> style)
    {
        ThinkingEnded();
        Activity();

        WriteIndent();
        WriteLineSpinnerSafe(string.IsNullOrEmpty(message) ? style(icon) : $"{style(icon)} {message}");
    }

    /// <summary>
    /// Writes content while holding the gate and with any spinner cleared, so the
    /// background spinner can never interleave with (and overwrite) a partial line.
    /// </summary>
    private void WriteSpinnerSafe(Action write)
    {
        lock (_gate)
        {
            // Anything else being written must first close the open countdown line.
            FinalizeRateLimitLocked();
            ClearSpinnerLocked();
            write();
        }
    }

    private void WriteSpinnerSafe(string text) => WriteSpinnerSafe(() => _out.Write(text));

    private void WriteLineSpinnerSafe(string text) => WriteSpinnerSafe(() => _out.WriteLine(text));

    private void WriteIndent()
    {
        WriteSpinnerSafe(() => _out.Write("  "));
    }

    private void Activity(string? label = null)
    {
        lock (_gate)
        {
            FinalizeRateLimitLocked();
            FinalizeToolProgressLocked();
            ClearSpinnerLocked();
            _lastActivityUtc = DateTime.UtcNow;
            if (label is not null)
                _spinnerLabel = label;
        }
    }

    /// <summary>
    /// Arms the timer that redraws the rate-limit line once per whole second and closes it
    /// when the wait elapses. Caller must hold the gate.
    /// </summary>
    private void StartRateLimitCountdown(RateLimitRetryInfo info)
    {
        _rateLimitInfo = info;
        _rateLimitDeadline = _time.GetUtcNow() + info.Delay;
        _rateLimitLastShown = (int)Math.Ceiling(info.Delay.TotalSeconds);

        var delay = RateLimitCountdown.DelayUntilNextTick(_rateLimitDeadline, _time.GetUtcNow());
        if (delay <= TimeSpan.Zero)
            delay = TimeSpan.FromMilliseconds(1);

        _rateLimitTimer = _time.CreateTimer(OnRateLimitTick, null, delay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// One tick of the rate-limit countdown. Runs on the timer's callback thread; takes the
    /// gate because a renderer write may finalize (replace) the line at any moment.
    /// </summary>
    private void OnRateLimitTick(object? state)
    {
        try
        {
            lock (_gate)
            {
                if (_disposed || _rateLimitTimer is null)
                    return;

                var now = _time.GetUtcNow();
                var remaining = RateLimitCountdown.Remaining(_rateLimitDeadline, now);
                if (remaining <= TimeSpan.Zero)
                {
                    FinalizeRateLimitLocked();
                    return;
                }

                var shown = (int)Math.Ceiling(remaining.TotalSeconds);
                if (shown != _rateLimitLastShown && _rateLimitInfo is { } info)
                {
                    _rateLimitLastShown = shown;
                    WriteRateLimitLocked(info, remaining);
                }

                // Wake once at the next whole-second boundary rather than polling: the
                // reading only changes when the remaining time crosses a whole second. The
                // floor keeps a clock that returns the same instant from spinning.
                var delay = RateLimitCountdown.DelayUntilNextTick(_rateLimitDeadline, now);
                _rateLimitTimer.Change(
                    delay > TimeSpan.Zero ? delay : RateLimitCountdown.PollInterval,
                    Timeout.InfiniteTimeSpan);
            }
        }
        catch (Exception)
        {
            // A broken pipe or a timer racing shutdown must not take the agent down.
        }
    }

    /// <summary>
    /// Redraws the open rate-limit line with the remaining seconds, without ever emitting a
    /// newline. Every redraw overwrites the same cells and pads any leftover tail with
    /// spaces, so the seconds change in place no matter how the console interprets
    /// <c>\r</c> and <c>ESC[K</c>. A line wrap would move the cursor to the next row, so the
    /// notice is clipped to the console width - otherwise the redraw would land on a fresh
    /// line and read like a new message every second.
    /// </summary>
    /// <param name="remaining">Seconds still to wait, or null for the initial (full-delay) notice.</param>
    private void WriteRateLimitLocked(RateLimitRetryInfo info, TimeSpan? remaining)
    {
        // The icon stays fully visible; only the notice is clipped, so the wait is still
        // recognizable even on a very narrow console.
        const string Indent = "  ";

        var icon = Theme.ResultWarn.TrimEnd();
        var noticeWidth = Math.Max(1, Capabilities.Width - Indent.Length - DisplayWidth.Of(icon) - 1);
        var notice = Theme.Truncate(info.ToNotice(remaining), noticeWidth);

        var line = new StringBuilder(notice.Length + 32);

        // Overwrite in place: return to column 0 and blank the old line *before* drawing the
        // new one, in case a previous (longer) notice left cells beyond this one. This has to
        // come first: appending it after the text would erase the line that was just written,
        // which made the notice flash and vanish instead of counting down.
        if (_rateLimitColumn > 0)
            line.Append('\r').Append(Ansi.ClearToEndOfLine);

        line.Append(Indent).Append(Ansi.BoldYellow(icon)).Append(' ').Append(Ansi.BoldYellow(notice));

        // Pad the tail so a shrinking notice cannot leave the previous digits behind on a
        // console that ignores ESC[K.
        var cells = Indent.Length + DisplayWidth.Of(icon) + 1 + DisplayWidth.Of(notice);
        if (cells < _rateLimitColumn)
            line.Append(new string(' ', _rateLimitColumn - cells));

        _raw.Write(line.ToString());
        _raw.Flush();

        // Physical cells, not string length: the SGR wrappers occupy no cell, while the ⚠
        // glyph (or the ASCII "!!") occupies one.
        _rateLimitColumn = cells;
    }

    /// <summary>Closes the countdown line, if one is still open. Caller must hold the gate.</summary>
    private void FinalizeRateLimitLocked()
    {
        if (_rateLimitTimer is { } timer)
        {
            _rateLimitTimer = null;
            _rateLimitInfo = null;
            timer.Dispose();
        }

        if (!_rateLimitLineOpen)
            return;

        _rateLimitLineOpen = false;
        _rateLimitColumn = 0;
        _raw.Write(Environment.NewLine);
        _raw.Flush();
    }

    /// <summary>
    /// Ends the live tool-progress line, if one is open, and leaves the cursor at the start
    /// of the next row. Caller must hold the gate.
    /// </summary>
    private void FinalizeToolProgressLocked()
    {
        if (!_toolProgressOpen)
            return;

        _toolProgressOpen = false;
        _toolProgressText = null;
        _out.WriteLine();
        _out.Flush();
    }

    private void EnsureSpinner()
    {
        if (_disposed || !Capabilities.Ansi || !Capabilities.Interactive || _spinnerTask is not null)
            return;

        _spinnerCts = new CancellationTokenSource();
        var token = _spinnerCts.Token;

        _spinnerTask = Task.Run(async () =>
        {
            var frame = 0;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(SpinnerTickMs, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                lock (_gate)
                {
                    if (_spinnerLabel is null || _promptDepth > 0)
                        continue;

                    if ((DateTime.UtcNow - _lastActivityUtc).TotalMilliseconds < IdleThresholdMs)
                        continue;

                    // Only draw over an empty line (or the line this spinner already
                    // owns), so streaming text is never clobbered. No elapsed timer:
                    // it made the line churn on every tick and scramble the display.
                    if (!_spinnerVisible && !_out.AtLineStart)
                        continue;

                    var text = $"{_frames[frame++ % _frames.Length]} {_spinnerLabel}";
                    _raw.Write($"\r{Ansi.Dim(Theme.Truncate(text, Math.Min(60, Capabilities.Width - 2)))}{Ansi.ClearToEndOfLine}");
                    _raw.Flush();
                    _spinnerVisible = true;
                }
            }
        });
    }

    private void ClearSpinnerLocked()
    {
        if (!_spinnerVisible)
            return;

        _spinnerVisible = false;
        _raw.Write($"\r{Ansi.ClearToEndOfLine}");
    }

    private void StopSpinner()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_gate)
        {
            cts = _spinnerCts;
            task = _spinnerTask;
            _spinnerCts = null;
            _spinnerTask = null;
        }

        cts?.Cancel();

        try
        {
            task?.Wait(TimeSpan.FromMilliseconds(250));
        }
        catch (AggregateException)
        {
            // The spinner task is fire-and-forget; a cancelled task is not an error.
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        lock (_gate)
        {
            _spinnerLabel = null;
            ClearSpinnerLocked();
            FinalizeRateLimitLocked();
        }

        StopSpinner();
        _out.Flush();
    }

    private static string FormatElapsed(TimeSpan elapsed) =>
        elapsed.TotalSeconds < 1
            ? $"{elapsed.TotalMilliseconds:0}ms"
            : elapsed.TotalSeconds < 60
                ? $"{elapsed.TotalSeconds:0.#}s"
                : $"{(int)elapsed.TotalMinutes}m{elapsed.Seconds:00}s";

    private static string MarkupEscape(string value) => Markup.Escape(value ?? string.Empty);

    private void SafeWrite(Action action)
    {
        Activity();
        WriteSpinnerSafe(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex) when (ex is IOException or ArgumentException)
            {
                // A broken pipe or a hostile console must not take the agent down.
            }
        });
    }

    /// <summary>
    /// TextWriter wrapper that tracks whether the cursor sits at the start of a line,
    /// so the idle spinner knows when it is safe to draw without overwriting text that
    /// is still streaming. The spinner and spinner-clear writes bypass the wrapper
    /// (they write to the raw writer), so tracked column and physical cursor agree.
    /// </summary>
    private sealed class TrackingWriter : TextWriter
    {
        private readonly TextWriter _inner;
        private int _column;

        public TrackingWriter(TextWriter inner) => _inner = inner;

        /// <summary>True when nothing has been written on the current line yet.</summary>
        public bool AtLineStart => _column == 0;

        public override Encoding Encoding => _inner.Encoding;

        public override void Flush() => _inner.Flush();

        public override void Write(char value)
        {
            if (value == '\n' || value == '\r')
                _column = 0;
            else
                _column++;

            _inner.Write(value);
        }

        public override void Write(string? value)
        {
            if (value is not null)
            {
                foreach (var c in value)
                {
                    if (c == '\n' || c == '\r')
                        _column = 0;
                    else
                        _column++;
                }
            }

            _inner.Write(value);
        }
    }
}
