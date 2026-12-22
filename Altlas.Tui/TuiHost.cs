using Altlas.Core.Logging;
using Altlas.Ui;
using Terminal.Gui.App;
using Terminal.Gui.Drawing;
using Terminal.Gui.Drivers;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace Altlas.Tui;

/// <summary>
/// Owns the full-screen Terminal.Gui application. The transcript fills the top of the window and
/// scrolls on its own; the status line, streaming preview, input box and footer form a fixed
/// bottom panel so they never move while output arrives.
/// </summary>
/// <remarks>
/// Terminal.Gui must be driven from one thread. <see cref="Run"/> blocks the calling thread
/// (the UI thread) while the session runs on a worker thread. Every method that other threads
/// call (<see cref="Print"/>, <see cref="SetPreview"/>) marshals work to the UI thread.
/// </remarks>
public sealed class TuiHost : IDisposable
{
    private const int PreviewRows = 6;
    private const int FooterRows = 2;
    private const int MaxInputRows = 6;
    private const int RuleLength = 1000;

    // Reserved for the future background panel. Zero keeps it collapsed for now.
    private const int SidebarWidth = 0;
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(250);

    private readonly InputBroker _broker;
    private readonly Func<IReadOnlyList<string>> _history;
    private readonly IApplication _app;
    private readonly Runnable _root;
    private readonly TranscriptView _transcript;
    private readonly View _sidebar;
    private readonly View _bottom;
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
    private int _inputRows = 1;
    private int _previewRows;
    private string _previewText = string.Empty;
    private bool _mouseCaptured = true;
    private bool _disposed;

    /// <summary>Ctrl+C: the session decides what to cancel before the active read is cancelled.</summary>
    public Action? CtrlCPressed { get; set; }

    /// <summary>Creates the app. Call only when the terminal is interactive.</summary>
    /// <param name="broker">Source of the active read, status and footer.</param>
    /// <param name="history">Submitted inputs, oldest first, for Up/Down recall.</param>
    /// <param name="theme">Supplies the rule glyph that frames the input box.</param>
    public TuiHost(InputBroker broker, Func<IReadOnlyList<string>> history, Theme theme)
    {
        _broker = broker;
        _history = history;

        _app = Application.Create();
        _app.AppModel = AppModel.FullScreen;
        _app.Init(DriverRegistry.Names.ANSI);

        // Label clips to its width, so a fixed-length rule covers any terminal width.
        var ruleText = new string(theme.Horizontal, RuleLength);
        var ruleScheme = new Scheme(new Attribute(Color.Cyan, Color.None));
        var plain = new Attribute(Color.None, Color.None);

        _status = new Label { Width = Dim.Fill(), Height = 1 };

        // The preview only takes space while a block streams; it grows upward from the fixed
        // input area, so an idle prompt has no blank gap above it.
        _preview = new Label { Width = Dim.Fill(), Height = 0, Visible = false };
        _topRule = new Label { Width = Dim.Fill(), Height = 1, Text = ruleText };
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
        _input.SetScheme(new Scheme(plain) { Focus = plain, Editable = plain });
        _bottomRule = new Label { Y = Pos.Bottom(_input), Width = Dim.Fill(), Height = 1, Text = ruleText };
        _bottomRule.SetScheme(ruleScheme);
        _footer = new Label { Y = Pos.Bottom(_bottomRule), Width = Dim.Fill(), Height = FooterRows };

        // A focusable container is required: a View with CanFocus = false blocks focus from
        // reaching the input TextView inside it. NoStop keeps the container itself from being
        // a focus target, so no stray cursor is drawn above the input.
        _bottom = new View { CanFocus = true, TabStop = TabBehavior.NoStop };
        _bottom.Add(_status, _preview, _topRule, _promptLabel, _input, _bottomRule, _footer);

        _transcript = new TranscriptView();
        _transcript.SetScheme(new Scheme(plain));

        _sidebar = new View
        {
            X = Pos.AnchorEnd(SidebarWidth),
            Y = 0,
            Width = SidebarWidth,
            Visible = SidebarWidth > 0,
        };

        _root = new Runnable { Width = Dim.Fill(), Height = Dim.Fill() };
        _root.Add(_transcript, _sidebar, _bottom);

        // The runnable owns focus until the layout is ready; keep the input focused so keystrokes
        // reach the TextView instead of the root container.
        _root.SubViewsLaidOut += (_, _) =>
        {
            if (!_input.HasFocus)
                _input.SetFocus();
        };

        LayoutPanels();

        // ContentsChanged fires on typing and InsertText; View.TextChanged does not.
        _input.ContentsChanged += (_, _) =>
        {
            _broker.SetDraft(_input.Text ?? string.Empty);
            FitInputHeight();
        };
        _app.Keyboard.KeyDown += OnKeyDown;
        _broker.Changed += () => SafeInvoke(Refresh);
        _broker.ConfirmHandler = ShowConfirmation;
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
        // Focus is only accepted once the main loop starts, so claim it from the first tick too.
        _app.AddTimeout(TimeSpan.Zero, () =>
        {
            _input.SetFocus();
            return false;
        });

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

        _app.Run(_root);
    }

    /// <summary>Appends styled lines to the transcript. Thread-safe.</summary>
    public void Print(IReadOnlyList<StyledLine> lines)
    {
        if (lines.Count == 0)
            return;

        var output = lines.Select(TuiText.Sanitize).ToList();
        SafeInvoke(() => _transcript.Append(output));
    }

    /// <summary>Replaces the preview block (the last few rows of the streaming output). Thread-safe.</summary>
    public void SetPreview(IReadOnlyList<StyledLine> lines)
    {
        var kept = lines.TakeLast(PreviewRows).ToList();
        var text = string.Join('\n', kept.Select(line => TuiText.Sanitize(line.Text)));
        SafeInvoke(() =>
        {
            _previewText = text;
            var changed = kept.Count != _previewRows;
            _previewRows = kept.Count;
            _preview.Text = text;
            _preview.Visible = _previewRows > 0;
            if (changed)
                LayoutPanels();
        });
    }

    /// <summary>
    /// Sizes the transcript and the bottom panel. Everything in the bottom panel except the
    /// preview is anchored to the window edge; the preview grows upward, so the status line, input
    /// box and footer keep their rows while output streams.
    /// </summary>
    private void LayoutPanels()
    {
        var fixedRows = 1 + _inputRows + 1 + FooterRows;
        var panelRows = fixedRows + 1 + _previewRows;

        _topRule.Y = Pos.AnchorEnd(fixedRows);
        _promptLabel.Y = Pos.Bottom(_topRule);
        _status.Y = Pos.AnchorEnd(fixedRows + 1);
        _preview.Y = Pos.AnchorEnd(fixedRows + 1 + _previewRows);
        _preview.Height = _previewRows;

        _transcript.X = 0;
        _transcript.Y = 0;
        _transcript.Width = Dim.Fill(SidebarWidth);
        _transcript.Height = Dim.Fill(panelRows);

        _bottom.X = 0;
        _bottom.Y = Pos.AnchorEnd(panelRows);
        _bottom.Width = Dim.Fill();
        _bottom.Height = panelRows;

        _sidebar.Height = Dim.Fill(panelRows);

        _root.SetNeedsLayout();
        _root.SetNeedsDraw();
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
        else if (code == KeyCode.PageUp)
        {
            _transcript.ScrollPage(-1);
        }
        else if (code == KeyCode.PageDown)
        {
            _transcript.ScrollPage(1);
        }
        else if (code == KeyCode.F2)
        {
            ToggleMouseCapture();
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
        _transcript.ScrollToBottom();
    }

    /// <summary>
    /// Releases or recaptures the mouse. Terminals only do native text selection when the app is
    /// not reporting mouse events, so F2 switches between wheel scrolling and select/copy.
    /// </summary>
    private void ToggleMouseCapture()
    {
        _mouseCaptured = !_mouseCaptured;

        try
        {
            _app.Mouse.IsMouseDisabled = !_mouseCaptured;
        }
        catch (InvalidOperationException ex)
        {
            Log.Debug("tui", $"Mouse toggle failed: {ex.Message}");
            return;
        }

        _transcript.Append([
            StyledLine.Of(
                _mouseCaptured
                    ? "Mouse captured again - wheel scrolls the transcript; F2 releases it for selection."
                    : "Mouse released - drag to select and copy; F2 recaptures it for wheel scrolling.",
                TextRole.Muted)
        ]);
    }

    private bool IsMultiline() => (_input.Text ?? string.Empty).Contains('\n');

    /// <summary>Grows the input with its line count, up to <see cref="MaxInputRows"/>; the rest scrolls.</summary>
    private void FitInputHeight()
    {
        var rows = (_input.Text ?? string.Empty).Split('\n').Length;
        var clamped = Math.Clamp(rows, 1, MaxInputRows);
        if (clamped == _inputRows)
            return;

        _inputRows = clamped;
        _input.Height = _inputRows;
        LayoutPanels();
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

    /// <summary>
    /// Shows a modal yes/no dialog on the UI thread and blocks the caller until it closes.
    /// Returns null when the dialog cannot be shown, so the caller can fall back to a line read.
    /// </summary>
    private bool? ShowConfirmation(string title, IReadOnlyList<string> lines, bool defaultYes)
    {
        if (_disposed)
            return null;

        bool? answer = null;
        using var completed = new ManualResetEventSlim(false);

        try
        {
            _app.Invoke(() =>
            {
                try
                {
                    string[] buttons = defaultYes ? ["Allow", "Deny"] : ["Deny", "Allow"];
                    var choice = MessageBox.Query(_app, title, string.Join('\n', lines), true, buttons);
                    answer = choice == (defaultYes ? 0 : 1);
                }
                catch (Exception ex)
                {
                    Log.Error("tui", "The confirmation dialog failed", ex);
                    answer = null;
                }
                finally
                {
                    // Restore the input caret after the modal closes.
                    _input.SetFocus();
                    completed.Set();
                }
            });
        }
        catch (InvalidOperationException ex)
        {
            Log.Debug("tui", $"Confirmation dialog dropped: {ex.Message}");
            return null;
        }

        completed.Wait();
        return answer;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _broker.ConfirmHandler = null;
        _app.Keyboard.KeyDown -= OnKeyDown;
        _root.Dispose();
        _app.Dispose();
    }
}
