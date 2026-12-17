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
    private readonly string[] _frames;

    private CancellationTokenSource? _spinnerCts;
    private Task? _spinnerTask;
    private string? _spinnerLabel;
    private bool _spinnerVisible;
    private DateTime _lastActivityUtc = DateTime.UtcNow;

    /// <summary>Drives the live countdown shown while waiting out a 429 backoff.</summary>
    private const int RateLimitTickMs = 250;

    private CancellationTokenSource? _rateLimitCts;
    private Task? _rateLimitTask;
    private DateTime _rateLimitDeadline;
    private bool _rateLimitLineOpen;

    /// <summary>
    /// Visible width of the rate-limit line, tracked in physical cells. Console cells, not
    /// string length: the ⚠ glyph is one cell, while an SGR escape sequence is zero.
    /// </summary>
    private int _rateLimitColumn;

    private bool _thinkingActive;
    private bool _answerActive;
    private bool _disposed;

    public SpectreRenderer(ConsoleCapabilities? capabilities = null, TextWriter? output = null)
    {
        Capabilities = capabilities ?? ConsoleCapabilities.Detect();
        Theme = new Theme(Capabilities);
        _raw = output ?? Console.Out;
        _out = new TrackingWriter(_raw);
        _frames = Capabilities.Unicode ? SpinnerFrames : SpinnerFramesAscii;

        _console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(_out),
        });

        _markdown = new MarkdownStreamRenderer(_out, Theme, Capabilities.Ansi);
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
        var hint = "Type /help for commands. ESC interrupts a turn; Ctrl+C exits.";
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
            _lastActivityUtc = DateTime.UtcNow;
            EnsureSpinner();
        }
    }

    public void TurnEnded()
    {
        lock (_gate)
        {
            _spinnerLabel = null;
            ClearSpinnerLocked();
        }

        StopSpinner();

        Flush();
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

        // Reasoning arrives in small deltas; normalize newlines so the block stays
        // readable and never collides with the next tool line.
        var normalized = chunk.Replace("\r\n", "\n");
        WriteSpinnerSafe(Capabilities.Ansi ? Ansi.Dim(normalized) : normalized);
        _out.Flush();
    }

    public void ThinkingEnded()
    {
        if (!_thinkingActive)
            return;

        _thinkingActive = false;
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

    public void ToolCall(string toolName, string argumentSummary)
    {
        ThinkingEnded();
        Activity(label: $"Running {toolName}");

        WriteIndent();
        WriteSpinnerSafe(() =>
        {
            var arrow = Capabilities.Ansi ? Ansi.BoldCyan(Theme.ToolArrow.TrimEnd()) : Theme.ToolArrow.TrimEnd();
            var name = Capabilities.Ansi ? Ansi.Bold(toolName) : toolName;
            var args = Capabilities.Ansi ? Ansi.Gray(argumentSummary) : argumentSummary;

            _out.Write($"{arrow} {name}");
            if (!string.IsNullOrEmpty(args))
                _out.Write($" {args}");
            _out.WriteLine();
        });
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
            ClearSpinnerLocked();
            _lastActivityUtc = DateTime.UtcNow;
            if (label is not null)
                _spinnerLabel = label;
        }
    }

    /// <summary>
    /// Starts the task that redraws the rate-limit line with the remaining seconds until
    /// the wait elapses, then closes the line.
    /// </summary>
    private void StartRateLimitCountdown(RateLimitRetryInfo info)
    {
        var cts = new CancellationTokenSource();
        _rateLimitCts = cts;
        _rateLimitDeadline = DateTime.UtcNow + info.Delay;
        var token = cts.Token;

        _rateLimitTask = Task.Run(async () =>
        {
            try
            {
                // Poll often so the line closes promptly, but only redraw when the whole
                // second changes: the countdown reads 5s, 4s, 3s, ... with no decimals.
                var lastShown = -1;

                while (!token.IsCancellationRequested)
                {
                    var remaining = _rateLimitDeadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero)
                        break;

                    var shown = (int)Math.Ceiling(remaining.TotalSeconds);
                    if (shown == lastShown)
                    {
                        await Task.Delay(RateLimitTickMs, token);
                        continue;
                    }

                    lastShown = shown;

                    lock (_gate)
                    {
                        if (_disposed || token.IsCancellationRequested)
                            break;

                        WriteRateLimitLocked(info, remaining);
                    }
                }
            }
            catch (Exception)
            {
                // A broken pipe or a cancelled task must not take the agent down.
            }
            finally
            {
                lock (_gate)
                {
                    // A newer notice (or a renderer write) may already have replaced this one.
                    if (ReferenceEquals(_rateLimitCts, cts))
                        FinalizeRateLimitLocked();
                }
            }
        });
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
        var noticeWidth = Math.Max(1, Capabilities.Width - Indent.Length - icon.Length - 1);
        var notice = Theme.Truncate(info.ToNotice(remaining), noticeWidth);

        var line = new StringBuilder(notice.Length + 32);
        line.Append(Indent).Append(Ansi.BoldYellow(icon)).Append(' ').Append(Ansi.BoldYellow(notice));

        // Overwrite in place: return to column 0 and blank the rest of the old line, in case
        // a previous (longer) notice left cells beyond this one.
        if (_rateLimitColumn > 0)
            line.Append('\r').Append(Ansi.ClearToEndOfLine);

        // Pad the tail so a shrinking notice cannot leave the previous digits behind.
        var cells = Indent.Length + Ansi.Strip(icon).Length + 1 + Ansi.Strip(notice).Length;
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
        if (_rateLimitTask is null)
            return;

        _rateLimitCts?.Cancel();
        _rateLimitTask = null;
        _rateLimitCts = null;

        if (!_rateLimitLineOpen)
            return;

        _rateLimitLineOpen = false;
        _rateLimitColumn = 0;
        _raw.Write(Environment.NewLine);
        _raw.Flush();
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
                    if (_spinnerLabel is null)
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
