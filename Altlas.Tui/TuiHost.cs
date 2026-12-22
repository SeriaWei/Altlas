using System.Text;
using Altlas.Core.Logging;
using Altlas.Ui;
using Terminal.Gui.App;
using Terminal.Gui.Drawing;
using Terminal.Gui.Drivers;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using Attribute = Terminal.Gui.Drawing.Attribute;
using GuiTextStyle = Terminal.Gui.Drawing.TextStyle;

namespace Altlas.Tui;

/// <summary>
/// Owns the inline Terminal.Gui application. Output is printed above a small live region at
/// the bottom of the terminal (native scrollback is kept); the live region holds the status
/// line, a preview of the streaming answer, the input box and the footer.
/// </summary>
/// <remarks>
/// Terminal.Gui must be driven from one thread. <see cref="Run"/> blocks the calling thread
/// (the UI thread) while the session runs on a worker thread. Every method that other threads
/// call (<see cref="Print"/>, <see cref="SetPreview"/>) marshals work to the UI thread.
/// </remarks>
public sealed class TuiHost : IDisposable
{
    private const int PreviewRows = 6;
    private const int RuleLength = 1000;
    private const int MaxInputRows = 6;
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(250);

    private readonly InputBroker _broker;
    private readonly Func<IReadOnlyList<string>> _history;
    private readonly IApplication _app;
    private readonly Runnable _live;
    private readonly Label _status;
    private readonly Label _preview;
    private readonly Label _topRule;
    private readonly Label _promptLabel;
#pragma warning disable CS0618 // TextView is obsolete; Terminal.Gui.Editor 2.5.7 targets a different Terminal.Gui version and would add a dependency for one input line.
    private readonly TextView _input;
#pragma warning restore CS0618
    private readonly Label _bottomRule;
    private readonly Label _footer;

    private long _shownRequestId = -1;
    private int _historyIndex = -1;
    private string _previewText = string.Empty;
    private bool _disposed;

    /// <summary>Ctrl+C: the session decides what to cancel before the active read is cancelled.</summary>
    public Action? CtrlCPressed { get; set; }

    /// <summary>Creates the inline app. Call only when the terminal is interactive.</summary>
    /// <param name="broker">Source of the active read, status and footer.</param>
    /// <param name="history">Submitted inputs, oldest first, for Up/Down recall.</param>
    /// <param name="theme">Supplies the rule glyph that frames the input box.</param>
    public TuiHost(InputBroker broker, Func<IReadOnlyList<string>> history, Theme theme)
    {
        _broker = broker;
        _history = history;

        _app = Application.Create();
        _app.AppModel = AppModel.Inline;
        _app.Init(DriverRegistry.Names.ANSI);

        // Label clips to its width, so a fixed-length rule covers any terminal width.
        var ruleText = new string(theme.Horizontal, RuleLength);
        var ruleScheme = new Scheme(new Attribute(Color.Cyan, Color.None));

        _status = new Label { Width = Dim.Fill(), Height = 1 };
        _preview = new Label { Y = Pos.Bottom(_status), Width = Dim.Fill(), Height = Dim.Auto(DimAutoStyle.Text) };
        _topRule = new Label { Y = Pos.Bottom(_preview), Width = Dim.Fill(), Height = 1, Text = ruleText };
        _topRule.SetScheme(ruleScheme);
        _promptLabel = new Label { Y = Pos.Bottom(_topRule), Height = 1 };
#pragma warning disable CS0618 // See the field declaration for why TextView is kept.
        _input = new TextView
        {
            X = Pos.Right(_promptLabel),
            Y = Pos.Top(_promptLabel),
            Width = Dim.Fill(),
            Height = 1,
            Multiline = true,
            WordWrap = true,
            ScrollBars = false,
        };
#pragma warning restore CS0618
        // Terminal-default colors: the focused scheme would otherwise be derived as a shaded background.
        var plain = new Attribute(Color.None, Color.None);
        _input.SetScheme(new Scheme(plain) { Focus = plain, Editable = plain });
        _bottomRule = new Label { Y = Pos.Bottom(_input), Width = Dim.Fill(), Height = 1, Text = ruleText };
        _bottomRule.SetScheme(ruleScheme);
        _footer = new Label { Y = Pos.Bottom(_bottomRule), Width = Dim.Fill(), Height = Dim.Auto(DimAutoStyle.Text) };

        _live = new Runnable
        {
            Width = Dim.Fill(),
            Height = Dim.Auto(DimAutoStyle.Content, minimumContentDim: 3),
        };
        _live.Add(_status, _preview, _topRule, _promptLabel, _input, _bottomRule, _footer);

        // ContentsChanged fires on typing and InsertText; View.TextChanged does not.
        _input.ContentsChanged += (_, _) =>
        {
            _broker.SetDraft(_input.Text ?? string.Empty);
            FitInputHeight();
        };
        _app.Keyboard.KeyDown += OnKeyDown;
        _broker.Changed += () => SafeInvoke(Refresh);
        _app.AddTimeout(RefreshInterval, () =>
        {
            if (!_disposed)
                Refresh();

            return !_disposed;
        });
    }

    /// <summary>
    /// Runs <paramref name="session"/> on a worker thread and pumps the UI on the calling thread
    /// until the session finishes.
    /// </summary>
    public void Run(Func<Task> session)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await session();
            }
            catch (Exception ex)
            {
                Log.Error("tui", "The session failed", ex);
            }
            finally
            {
                SafeInvoke(() => _app.RequestStop());
            }
        });

        _app.Run(_live);
    }

    /// <summary>Prints styled lines above the live region. Thread-safe.</summary>
    public void Print(IReadOnlyList<StyledLine> lines)
    {
        if (lines.Count == 0)
            return;

        var output = lines.Select(ToInlineLine).ToList();
        SafeInvoke(() => _ = _app.PrintAboveAsync(output, CancellationToken.None));
    }

    /// <summary>Replaces the preview block (the last few rows of the streaming output). Thread-safe.</summary>
    public void SetPreview(IReadOnlyList<StyledLine> lines)
    {
        var text = string.Join('\n', lines.TakeLast(PreviewRows).Select(line => Sanitize(line.Text)));
        SafeInvoke(() =>
        {
            _previewText = text;
            _preview.Text = text;
        });
    }

    private void Refresh()
    {
        var active = _broker.Active;
        if (active is null)
        {
            if (_shownRequestId != -1)
            {
                _shownRequestId = -1;
                SetInputText(string.Empty);
            }

            _promptLabel.Text = string.Empty;
        }
        else
        {
            if (active.Id != _shownRequestId)
            {
                _shownRequestId = active.Id;
                _historyIndex = -1;
                SetInputText(active.Draft);
            }

            _promptLabel.Text = active.Prompt;
        }

        _status.Text = _broker.StatusProvider?.Invoke() ?? string.Empty;
        _preview.Text = _previewText;

        var footer = _broker.FooterProvider?.Invoke();
        _footer.Text = footer is null
            ? string.Empty
            : $"{footer.WorkingDirectory}\n{footer.Status}   {footer.Hint}";
    }

    private void OnKeyDown(object? sender, Key key)
    {
        var handled = true;
        var code = key.KeyCode & ~KeyCode.CtrlMask & ~KeyCode.ShiftMask & ~KeyCode.AltMask;

        if (key.IsCtrl && code == KeyCode.C)
        {
            CtrlCPressed?.Invoke();
            _broker.CancelActive();
        }
        else if (key.IsCtrl && code == KeyCode.D && string.IsNullOrEmpty(_input.Text))
        {
            _broker.EndInput();
        }
        else if (key.IsCtrl && code == KeyCode.P)
        {
            _broker.CycleModelRequested?.Invoke();
        }
        else if (code == KeyCode.Esc)
        {
            _broker.HandleEscape();
        }
        else if (code == KeyCode.Enter)
        {
            HandleEnter(key);
        }
        else if (code == KeyCode.Tab)
        {
            CompleteWord();
        }
        else if (code == KeyCode.CursorUp && !IsMultiline())
        {
            RecallHistory(older: true);
        }
        else if (code == KeyCode.CursorDown && !IsMultiline())
        {
            RecallHistory(older: false);
        }
        else
        {
            handled = false;
        }

        key.Handled = handled;
    }

    /// <summary>
    /// Bare Enter submits. Shift+Enter or Alt+Enter inserts a line break at the caret, and a
    /// trailing backslash continues the line (the backslash is dropped).
    /// </summary>
    private void HandleEnter(Key key)
    {
        if (_broker.Active is null)
            return;

        if (key.IsShift || key.IsAlt)
        {
            _input.InsertText("\n");
            return;
        }

        var text = _input.Text ?? string.Empty;
        if (text.EndsWith('\\'))
        {
            SetInputText(text[..^1] + "\n");
            return;
        }

        SetInputText(string.Empty);
        _broker.Submit(text);
    }

    private bool IsMultiline() => (_input.Text ?? string.Empty).Contains('\n');

    /// <summary>Grows the input with its line count, up to <see cref="MaxInputRows"/>; the rest scrolls.</summary>
    private void FitInputHeight()
    {
        var rows = (_input.Text ?? string.Empty).Split('\n').Length;
        _input.Height = Math.Clamp(rows, 1, MaxInputRows);
    }

    /// <summary>Replaces the input text programmatically, keeping the caret at the end and the height in step.</summary>
    private void SetInputText(string text)
    {
        _input.Text = text;
        _input.MoveEnd();
        FitInputHeight();
    }

    private void CompleteWord()
    {
        var active = _broker.Active;
        if (active?.Complete is null)
            return;

        var text = _input.Text ?? string.Empty;
        var start = text.LastIndexOf(' ') + 1;
        var word = text[start..];
        var candidates = active.Complete(word).Distinct().OrderBy(c => c, StringComparer.Ordinal).ToList();
        if (candidates.Count == 0)
            return;

        var common = candidates[0];
        foreach (var candidate in candidates.Skip(1))
        {
            var length = 0;
            while (length < common.Length && length < candidate.Length && common[length] == candidate[length])
                length++;
            common = common[..length];
        }

        var suffix = candidates.Count == 1 ? " " : string.Empty;
        SetInputText(text[..start] + common + suffix);
    }

    private void RecallHistory(bool older)
    {
        var history = _history();
        if (history.Count == 0)
            return;

        if (_historyIndex == -1)
        {
            if (!older)
                return;

            _historyIndex = history.Count;
        }

        _historyIndex = older
            ? Math.Max(0, _historyIndex - 1)
            : Math.Min(history.Count, _historyIndex + 1);

        SetInputText(_historyIndex == history.Count ? string.Empty : history[_historyIndex]);
    }

    private void SafeInvoke(Action action)
    {
        if (_disposed)
            return;

        try
        {
            _app.Invoke(action);
        }
        catch (InvalidOperationException ex)
        {
            Log.Debug("tui", $"UI call dropped: {ex.Message}");
        }
    }

    private static InlineOutputLine ToInlineLine(StyledLine line)
    {
        var spans = line.Spans
            .Select(span => new InlineOutputSpan(Sanitize(span.Text), new Attribute(ToColor(span.Role), Color.None, ToTextStyle(span.Style))))
            .ToList();
        return new InlineOutputLine(spans);
    }

    /// <summary>
    /// <see cref="Terminal.Gui"/> rejects raw control characters in inline output, so tabs expand to spaces
    /// and every other control character is dropped.
    /// </summary>
    private static string Sanitize(string text)
    {
        if (!text.Any(char.IsControl))
            return text;

        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch == '\t')
                builder.Append("    ");
            else if (!char.IsControl(ch))
                builder.Append(ch);
        }

        return builder.ToString();
    }

    private static Color ToColor(TextRole role) => role switch
    {
        TextRole.Muted => Color.Gray,
        TextRole.Accent => Color.Cyan,
        TextRole.Heading => Color.White,
        TextRole.Code => Color.Yellow,
        TextRole.Link => Color.Blue,
        TextRole.Quote => Color.Gray,
        TextRole.Success => Color.Green,
        TextRole.Warning => Color.Yellow,
        TextRole.Error => Color.Red,
        TextRole.User => Color.Cyan,
        _ => Color.None,
    };

    private static GuiTextStyle ToTextStyle(TextStyle style)
    {
        var result = GuiTextStyle.None;
        if (style.HasFlag(TextStyle.Bold))
            result |= GuiTextStyle.Bold;
        if (style.HasFlag(TextStyle.Italic))
            result |= GuiTextStyle.Italic;
        if (style.HasFlag(TextStyle.Strike))
            result |= GuiTextStyle.Strikethrough;
        return result;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _app.Keyboard.KeyDown -= OnKeyDown;
        _live.Dispose();
        _app.Dispose();
    }
}
