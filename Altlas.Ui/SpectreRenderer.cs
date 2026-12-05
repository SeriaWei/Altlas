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
/// immediately. A background idle spinner gives feedback while the model is thinking or
/// a tool is running, and is suppressed entirely when the console is redirected.
/// </summary>
public sealed class SpectreRenderer : IRenderer
{
    private static readonly string[] SpinnerFrames = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"];
    private static readonly string[] SpinnerFramesAscii = ["|", "/", "-", "\\"];

    private static string PlainText(string value) => value;

    private const int IdleThresholdMs = 350;
    private const int SpinnerTickMs = 90;

    private readonly object _gate = new();
    private readonly TextWriter _out;
    private readonly IAnsiConsole _console;
    private readonly MarkdownStreamRenderer _markdown;
    private readonly string[] _frames;

    private CancellationTokenSource? _spinnerCts;
    private Task? _spinnerTask;
    private string? _spinnerLabel;
    private bool _spinnerVisible;
    private DateTime _lastActivityUtc = DateTime.UtcNow;
    private DateTime _turnStartedUtc = DateTime.UtcNow;

    private bool _thinkingActive;
    private bool _answerActive;
    private bool _disposed;

    public SpectreRenderer(ConsoleCapabilities? capabilities = null, TextWriter? output = null)
    {
        Capabilities = capabilities ?? ConsoleCapabilities.Detect();
        Theme = new Theme(Capabilities);
        _out = output ?? Console.Out;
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
            $"[bold]Tools[/]      {MarkupEscape(string.Join(", ", info.Tools))}",
            $"[bold]Context[/]    {MarkupEscape(info.Instructions)}",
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
        _out.WriteLine();
        var hint = $"Type /help for commands. Ctrl+C interrupts a running turn.";
        _out.WriteLine(Capabilities.Ansi ? Ansi.Gray(hint) : hint);
        _out.Flush();
    }

    public void Rule(string title)
    {
        Activity();
        SafeWrite(() => _console.Write(new Rule(MarkupEscape(title)) { Border = BoxBorder.Rounded }));
        _out.Flush();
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

        _out.Flush();
    }

    // -------------------------------------------------------- turn lifecycle

    public void TurnStarted()
    {
        lock (_gate)
        {
            _turnStartedUtc = DateTime.UtcNow;
            _lastActivityUtc = DateTime.UtcNow;
            _spinnerLabel = "Thinking";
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
        Activity(label: "Thinking");

        if (_thinkingActive)
            return;

        _thinkingActive = true;
        WriteIndent();
        _out.WriteLine(Capabilities.Ansi ? Ansi.Cyan(Theme.ThinkingOpen) : Theme.ThinkingOpen);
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
        _out.Write(Capabilities.Ansi ? Ansi.Dim(normalized) : normalized);
        _out.Flush();
    }

    public void ThinkingEnded()
    {
        if (!_thinkingActive)
            return;

        _thinkingActive = false;
        _out.WriteLine();
        WriteIndent();
        _out.WriteLine(Capabilities.Ansi ? Ansi.Dim(Theme.ThinkingClose) : Theme.ThinkingClose);
        _out.Flush();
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
            _out.WriteLine();
        }

        _markdown.Write(chunk);
        _out.Flush();
    }

    public void AnswerEnded()
    {
        if (!_answerActive)
            return;

        _answerActive = false;
        _markdown.Flush();
        _out.WriteLine();
        _out.Flush();
    }

    // ------------------------------------------------------------------ tools

    public void ToolCall(string toolName, string argumentSummary)
    {
        ThinkingEnded();
        Activity(label: $"Running {toolName}");

        WriteIndent();
        var arrow = Capabilities.Ansi ? Ansi.BoldCyan(Theme.ToolArrow.TrimEnd()) : Theme.ToolArrow.TrimEnd();
        var name = Capabilities.Ansi ? Ansi.Bold(toolName) : toolName;
        var args = Capabilities.Ansi ? Ansi.Gray(argumentSummary) : argumentSummary;

        _out.Write($"{arrow} {name}");
        if (!string.IsNullOrEmpty(args))
            _out.Write($" {args}");
        _out.WriteLine();
        _out.Flush();
    }

    public void ToolResult(string toolName, string summary, TimeSpan elapsed, ToolOutcome outcome)
    {
        Activity(label: "Thinking");

        WriteIndent();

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
        _out.Flush();
    }

    // --------------------------------------------------------------- messages

    public void Info(string message) => Emit(message, Theme.Accent.TrimEnd(), Capabilities.Ansi ? Ansi.Cyan : PlainText);

    public void Success(string message) => Emit(message, Theme.ResultOk.TrimEnd(), Capabilities.Ansi ? Ansi.BoldGreen : PlainText);

    public void Warn(string message) => Emit(message, Theme.ResultWarn.TrimEnd(), Capabilities.Ansi ? Ansi.BoldYellow : PlainText);

    public void Error(string message) => Emit(message, Theme.ResultFail.TrimEnd(), Capabilities.Ansi ? Ansi.BoldRed : PlainText);

    public void Write(string text)
    {
        Activity();
        _out.Write(text);
        _out.Flush();
    }

    public void WriteLine(string text = "")
    {
        Activity();
        _out.WriteLine(text);
        _out.Flush();
    }

    public void Flush() => _out.Flush();

    // -------------------------------------------------------------- internals

    private void Emit(string message, string icon, Func<string, string> style)
    {
        ThinkingEnded();
        Activity();

        WriteIndent();
        _out.WriteLine(string.IsNullOrEmpty(message) ? style(icon) : $"{style(icon)} {message}");
        _out.Flush();
    }

    private void WriteIndent()
    {
        lock (_gate)
        {
            ClearSpinnerLocked();
        }

        _out.Write("  ");
    }

    private void Activity(string? label = null)
    {
        lock (_gate)
        {
            ClearSpinnerLocked();
            _lastActivityUtc = DateTime.UtcNow;
            if (label is not null)
                _spinnerLabel = label;
        }
    }

    private void EnsureSpinner()
    {
        if (_disposed || !Capabilities.Ansi || !Capabilities.Interactive || _spinnerTask is not null)
            return;

        _spinnerCts = new CancellationTokenSource();
        var token = _spinnerCts.Token;
        var started = _turnStartedUtc;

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

                    var elapsed = TimeSpan.FromTicks(DateTime.UtcNow.Ticks - started.Ticks);
                    var text = $"{_frames[frame++ % _frames.Length]} {_spinnerLabel} ({FormatElapsed(elapsed)})";
                    _out.Write($"\r{Ansi.Dim(Theme.Truncate(text, Math.Min(60, Capabilities.Width - 2)))}{Ansi.ClearToEndOfLine}");
                    _out.Flush();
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
        _out.Write($"\r{Ansi.ClearToEndOfLine}");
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
        try
        {
            action();
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            // A broken pipe or a hostile console must not take the agent down.
        }
    }
}