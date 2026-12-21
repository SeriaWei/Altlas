using System.Text;

namespace Altlas.Ui;

/// <summary>
/// Owns the full-screen terminal layout used by the interactive CLI: the transcript scrolls
/// in a scroll region above a fixed input box, while the editor paints the box on the rows
/// below. All terminal writes go through one lock so streaming output and the editor can
/// never interleave their escape sequences.
///
/// The screen also mirrors transcript output into an in-memory virtual buffer, which lets
/// the mouse wheel scroll back through the conversation even while running on the
/// alternate screen (where the terminal provides no native scrollback).
/// </summary>
public sealed class TerminalScreen : IDisposable
{
    private const int MaxHistoryRows = 5000;

    private readonly ConsoleCapabilities _capabilities;
    private readonly TextWriter _raw;
    private readonly object _gate = new();
    private readonly ScreenWriter _writer;

    private bool _active;
    private bool _disposed;
    private bool _outputCursorSaved;
    private bool _hasInputCaret;
    private int _width;
    private int _height;
    private int _regionBottom;
    private int _lastBoxRows;
    private List<string> _lastRows = new();
    private int _caretRow;
    private int _caretColumn;

    // --- virtual transcript mirror -------------------------------------------------

    private sealed class VCell
    {
        public int Column;
        public string Text = string.Empty;
        public int Width;
        public string Style = string.Empty;
    }

    private sealed class VRow
    {
        public List<VCell> Cells = new();
    }

    private readonly List<VRow> _history = new();
    private int _vCursorRow;
    private int _vCursorColumn;
    private string _vStyle = string.Empty;
    private int _escapeState;
    private readonly StringBuilder _csi = new();
    private char? _pendingHighSurrogate;
    private int _scrollOffset;
    private uint? _savedInputMode;

    public TerminalScreen(ConsoleCapabilities capabilities, TextWriter? output = null)
    {
        _capabilities = capabilities;
        _raw = output ?? Console.Out;
        _width = Math.Max(1, capabilities.Width);
        _height = Math.Max(1, capabilities.Height);
        _writer = new ScreenWriter(this);
    }

    /// <summary>Writer passed to the renderer and line editor; pass-through while inactive.</summary>
    public TextWriter Writer => _writer;

    public bool IsActive
    {
        get
        {
            lock (_gate)
                return _active;
        }
    }

    /// <summary>Current terminal width in cells, refreshed on resize when attached to a console.</summary>
    public int Width
    {
        get
        {
            lock (_gate)
                return _width;
        }
    }

    /// <summary>Current terminal height in rows.</summary>
    public int Height
    {
        get
        {
            lock (_gate)
                return _height;
        }
    }

    /// <summary>True when the transcript view is scrolled away from the live bottom.</summary>
    public bool IsScrolled
    {
        get
        {
            lock (_gate)
                return _scrollOffset > 0;
        }
    }

    /// <summary>
    /// Enters the alternate screen, clears it and enables bracketed paste and mouse-wheel
    /// reporting. Does nothing when the console cannot render ANSI control sequences.
    /// </summary>
    public void Activate()
    {
        lock (_gate)
        {
            if (_active || _disposed || !_capabilities.Interactive || !_capabilities.Ansi)
                return;

            RefreshSizeLocked();
            _savedInputMode = VirtualTerminal.TryEnableInput();
            _active = true;
            _outputCursorSaved = false;
            _hasInputCaret = false;
            _regionBottom = 0;
            _lastBoxRows = 0;
            _lastRows = new List<string>();
            _history.Clear();
            _vCursorRow = 0;
            _vCursorColumn = 0;
            _vStyle = string.Empty;
            _escapeState = 0;
            _csi.Clear();
            _pendingHighSurrogate = null;
            _scrollOffset = 0;

            // Stay on the main screen so the terminal's native scrollback, text selection
            // and copy keep working. The scroll region above the fixed input box keeps the
            // box in place while transcript lines scroll off into the scrollback. Bracketed
            // paste lets the editor tell a pasted newline from the Enter key.
            _raw.Write($"\x1b[2J\x1b[H{Ansi.EnableBracketedPaste}");
            _raw.Flush();
        }
    }

    /// <summary>Leaves the alternate screen and restores the terminal scroll region/cursor.</summary>
    public void Deactivate()
    {
        lock (_gate)
        {
            if (!_active)
                return;

            _active = false;
            _outputCursorSaved = false;
            _hasInputCaret = false;
            _regionBottom = 0;
            _scrollOffset = 0;
            _raw.Write(BuildDeactivateSequence());
            _raw.Flush();
            RestoreInputMode();
        }
    }

    /// <summary>
    /// Resets the scroll region, clears the fixed input box rows and leaves the cursor on
    /// the row just below the transcript so shutdown messages and the shell prompt print
    /// cleanly on the normal screen.
    /// </summary>
    private string BuildDeactivateSequence()
    {
        var boxRows = _lastBoxRows > 0 ? Math.Min(_lastBoxRows, _height) : Math.Min(3, _height);
        var boxStart = Math.Max(1, _height - boxRows + 1);
        var sb = new StringBuilder();
        sb.Append("\x1b[r");
        for (var row = boxStart; row <= _height; row++)
            sb.Append($"\x1b[{row};1H\x1b[2K");
        sb.Append($"\x1b[{boxStart};1H");
        sb.Append(Ansi.DisableBracketedPaste);
        sb.Append("\x1b[?25h");
        return sb.ToString();
    }

    private void RestoreInputMode()
    {
        if (_savedInputMode is { } mode)
        {
            _savedInputMode = null;
            VirtualTerminal.RestoreInput(mode);
        }
    }

    /// <summary>
    /// Writes transcript output into the scroll region above the input box and then puts the
    /// caret back in the editor, so streaming text never paints over the box.
    /// </summary>
    public void WriteOutput(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        lock (_gate)
        {
            if (!_active || _disposed)
            {
                _raw.Write(text);
                return;
            }

            var rowsBefore = _history.Count;
            FeedTranscript(text);

            if (_scrollOffset > 0)
            {
                // Keep the viewed slice stable while new output continues below.
                if (_history.Count > rowsBefore && _scrollOffset > 0)
                    _scrollOffset += _history.Count - rowsBefore;

                ClampScrollLocked();
                return;
            }

            EnsureRegionLocked();

            var sb = new StringBuilder(text.Length + 64);

            // Hide the cursor while the output cursor moves to the transcript and back;
            // otherwise the visible caret appears to bounce between the streaming text and
            // the input box on every chunk.
            sb.Append("\x1b[?25l");
            sb.Append(Ansi.RestoreCursor); // resume where transcript output left off
            sb.Append(text);
            sb.Append(Ansi.SaveCursor);    // remember the new transcript position
            if (_hasInputCaret)
                sb.Append($"\x1b[{_caretRow};{_caretColumn}H");
            sb.Append("\x1b[?25h");

            _raw.Write(sb.ToString());
        }
    }

    /// <summary>Scrolls the transcript by <paramref name="lines"/> (positive scrolls up/older).</summary>
    public void Scroll(int lines)
    {
        lock (_gate)
        {
            if (!_active || _disposed || lines == 0)
                return;

            var visible = Math.Max(1, _regionBottom > 0 ? _regionBottom : _height - Math.Min(3, _height - 1));
            var maxOffset = Math.Max(0, _history.Count - visible);
            var next = Math.Clamp(_scrollOffset + lines, 0, maxOffset);
            if (next == _scrollOffset)
                return;

            _scrollOffset = next;
            PaintOutputLocked();
        }
    }

    /// <summary>Scrolls the transcript by one page; positive direction goes to older output.</summary>
    public void ScrollPage(int direction)
    {
        lock (_gate)
        {
            var visible = Math.Max(1, _regionBottom - 1);
            var delta = direction * visible;
            var maxOffset = Math.Max(0, _history.Count - Math.Max(1, _regionBottom));
            var next = Math.Clamp(_scrollOffset + delta, 0, maxOffset);
            if (next == _scrollOffset || !_active || _disposed)
                return;

            _scrollOffset = next;
            PaintOutputLocked();
        }
    }

    /// <summary>
    /// Paints the complete fixed input box (borders, prompt/content rows and optional notice)
    /// at the bottom of the screen and places the caret at <paramref name="caretRow"/> /
    /// <paramref name="caretColumn"/> inside <paramref name="rows"/>.
    /// </summary>
    public void DrawFrame(IReadOnlyList<string> rows, int caretRow, int caretColumn)
    {
        if (rows.Count == 0)
            return;

        lock (_gate)
        {
            if (!_active || _disposed)
                return;

            var resized = RefreshSizeLocked();
            var boxRows = Math.Min(rows.Count, Math.Max(1, _height - 1));
            var newRegionBottom = Math.Max(1, _height - boxRows);
            var fullRepaint = false;
            var regionChanged = false;

            var sb = new StringBuilder(rows.Count * (Math.Max(1, _width) + 16));
            sb.Append(Ansi.SynchronizedUpdateBegin);

            if (resized)
            {
                sb.Append("\x1b[2J\x1b[H");
                _regionBottom = 0;
                _outputCursorSaved = false;
                _lastBoxRows = 0;
                _lastRows = new List<string>();
                fullRepaint = true;
            }

            if (_regionBottom != newRegionBottom)
            {
                _regionBottom = newRegionBottom;
                sb.Append($"\x1b[1;{_regionBottom}r");
                sb.Append($"\x1b[{_regionBottom};1H{Ansi.SaveCursor}");
                _outputCursorSaved = true;
                fullRepaint = true;
                regionChanged = true;
            }
            else if (!_outputCursorSaved)
            {
                sb.Append($"\x1b[{_regionBottom};1H{Ansi.SaveCursor}");
                _outputCursorSaved = true;
                fullRepaint = true;
                regionChanged = true;
            }

            var startRow = _height - boxRows + 1;

            // Rows that were part of a taller box are now transcript rows; clear them so
            // an old border/notice cannot linger just above the shrunken box.
            if (_lastBoxRows > boxRows)
            {
                var freedStart = _height - _lastBoxRows + 1;
                for (var r = freedStart; r < startRow; r++)
                    sb.Append($"\x1b[{r};1H{Ansi.ClearToEndOfLine}");
            }

            if (_lastRows.Count != boxRows)
                fullRepaint = true;

            // Only rewrite rows whose content actually changed; the borders stay put while
            // typing, which is what stops the box from flickering on every keystroke.
            for (var i = 0; i < boxRows; i++)
            {
                var row = rows[i];
                if (!fullRepaint && i < _lastRows.Count && _lastRows[i] == row)
                    continue;

                sb.Append($"\x1b[{startRow + i};1H");
                sb.Append(Ansi.ClearToEndOfLine);
                sb.Append(row);
            }

            _lastRows = new List<string>(boxRows);
            for (var i = 0; i < boxRows; i++)
                _lastRows.Add(rows[i]);
            _lastBoxRows = boxRows;

            var clampedRow = Math.Clamp(caretRow, 0, boxRows - 1);
            _caretRow = startRow + clampedRow;
            _caretColumn = Math.Clamp(caretColumn + 1, 1, Math.Max(1, _width));
            _hasInputCaret = true;

            sb.Append($"\x1b[{_caretRow};{_caretColumn}H");
            sb.Append(Ansi.SynchronizedUpdateEnd);
            _raw.Write(sb.ToString());

            if (resized || regionChanged)
                PaintOutputLocked();
            else
                _raw.Flush();
        }
    }

    /// <summary>Flushes the underlying terminal writer.</summary>
    public void Flush()
    {
        lock (_gate)
            _raw.Flush();
    }

    private void ClampScrollLocked()
    {
        var visible = Math.Max(1, _regionBottom);
        var maxOffset = Math.Max(0, _history.Count - visible);
        _scrollOffset = Math.Clamp(_scrollOffset, 0, maxOffset);
    }

    private void EnsureRegionLocked()
    {
        if (_regionBottom > 0)
            return;

        // Until the editor paints its first frame, reserve a three-row box so banner output
        // already lands in a scroll region rather than scrolling the box area.
        var defaultBox = Math.Min(Math.Max(1, _height - 1), 3);
        _regionBottom = Math.Max(1, _height - defaultBox);
        _raw.Write($"\x1b[1;{_regionBottom}r\x1b[{_regionBottom};1H{Ansi.SaveCursor}");
        _outputCursorSaved = true;
    }

    private bool RefreshSizeLocked()
    {
        if (!ReferenceEquals(_raw, Console.Out))
            return false;

        int width, height;
        try
        {
            width = Math.Max(1, Console.WindowWidth);
            height = Math.Max(1, Console.WindowHeight);
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or ArgumentException)
        {
            return false;
        }

        if (width == _width && height == _height)
            return false;

        _width = width;
        _height = height;
        return true;
    }

    // ------------------------------------------------------------ transcript mirror

    private void FeedTranscript(string text)
    {
        foreach (var c in text)
        {
            switch (_escapeState)
            {
                case 0:
                    if (c == '\x1b')
                    {
                        _escapeState = 1;
                        continue;
                    }

                    ProcessOutputChar(c);
                    break;

                case 1:
                    if (c == '[')
                    {
                        _escapeState = 2;
                        _csi.Clear();
                    }
                    else
                    {
                        // Not a CSI (e.g. ESC 7/8); ignore the sequence.
                        _escapeState = 0;
                    }

                    break;

                case 2:
                    if (c is >= '@' and <= '~')
                    {
                        ApplyCsi(_csi.ToString(), c);
                        _escapeState = 0;
                    }
                    else
                    {
                        _csi.Append(c);
                    }

                    break;
            }
        }
    }

    private void ProcessOutputChar(char c)
    {
        if (_pendingHighSurrogate is { } high)
        {
            _pendingHighSurrogate = null;
            if (char.IsLowSurrogate(c))
            {
                ProcessRune(new Rune(high, c));
                return;
            }

            ProcessRune(new Rune(high));
        }

        if (char.IsHighSurrogate(c))
        {
            _pendingHighSurrogate = c;
            return;
        }

        if (char.IsLowSurrogate(c))
            return;

        switch (c)
        {
            case '\r':
                _vCursorColumn = 0;
                return;
            case '\n':
                _vCursorRow++;
                EnsureRow(_vCursorRow);
                _vCursorColumn = 0;
                return;
            case '\t':
                var spaces = 4 - (_vCursorColumn % 4);
                for (var i = 0; i < spaces; i++)
                    ProcessRune(new Rune(' '));
                return;
        }

        if (c < ' ')
            return;

        ProcessRune(new Rune(c));
    }

    private void ProcessRune(Rune rune)
    {
        var width = DisplayWidth.Of(rune);
        if (width == 0)
        {
            // Combining mark: attach to the cell ending at the cursor, if any.
            EnsureRow(_vCursorRow);
            var row = _history[_vCursorRow];
            var previous = row.Cells.LastOrDefault(cell => cell.Column + cell.Width == _vCursorColumn);
            previous?.Text += rune.ToString();
            return;
        }

        if (_vCursorColumn + width > _width)
        {
            _vCursorRow++;
            EnsureRow(_vCursorRow);
            _vCursorColumn = 0;
        }

        EnsureRow(_vCursorRow);
        var target = _history[_vCursorRow];
        var start = _vCursorColumn;
        var end = start + width;

        target.Cells.RemoveAll(cell => cell.Column < end && cell.Column + cell.Width > start);

        var cell = new VCell
        {
            Column = start,
            Text = rune.ToString(),
            Width = width,
            Style = _vStyle,
        };

        var index = target.Cells.FindIndex(c => c.Column > start);
        if (index < 0)
            target.Cells.Add(cell);
        else
            target.Cells.Insert(index, cell);

        _vCursorColumn += width;

        if (_history.Count > MaxHistoryRows)
        {
            var remove = _history.Count - MaxHistoryRows;
            _history.RemoveRange(0, remove);
            _vCursorRow = Math.Max(0, _vCursorRow - remove);
        }
    }

    private void EnsureRow(int row)
    {
        while (_history.Count <= row)
            _history.Add(new VRow());
    }

    private static int FirstParameter(string parameters, int fallback)
    {
        if (string.IsNullOrEmpty(parameters))
            return fallback;

        var first = parameters.Split(';')[0];
        return int.TryParse(first, out var value) && value > 0 ? value : fallback;
    }

    private void ApplyCsi(string parameters, char final)
    {
        if (parameters.StartsWith('?'))
            return;

        switch (final)
        {
            case 'm':
                if (string.IsNullOrEmpty(parameters) || parameters == "0")
                    _vStyle = string.Empty;
                else
                    _vStyle += $"\x1b[{parameters}m";
                break;

            case 'A':
                _vCursorRow = Math.Max(0, _vCursorRow - FirstParameter(parameters, 1));
                break;

            case 'B':
                _vCursorRow += FirstParameter(parameters, 1);
                EnsureRow(_vCursorRow);
                break;

            case 'C':
                _vCursorColumn += FirstParameter(parameters, 1);
                break;

            case 'D':
                _vCursorColumn = Math.Max(0, _vCursorColumn - FirstParameter(parameters, 1));
                break;

            case 'G':
                _vCursorColumn = Math.Max(0, FirstParameter(parameters, 1) - 1);
                break;

            case 'K':
                if (_vCursorRow < _history.Count)
                {
                    var row = _history[_vCursorRow];
                    var mode = FirstParameter(parameters, 0);
                    if (mode == 2)
                        row.Cells.Clear();
                    else
                        row.Cells.RemoveAll(cell => cell.Column + cell.Width > _vCursorColumn);
                }

                break;

            case 'J':
                if (_vCursorRow < _history.Count)
                {
                    _history[_vCursorRow].Cells.RemoveAll(cell => cell.Column + cell.Width > _vCursorColumn);
                    if (_history.Count > _vCursorRow + 1)
                        _history.RemoveRange(_vCursorRow + 1, _history.Count - _vCursorRow - 1);
                }

                break;
        }
    }

    private string RenderRow(VRow row)
    {
        var sb = new StringBuilder();
        var column = 0;
        var currentStyle = string.Empty;

        foreach (var cell in row.Cells)
        {
            if (cell.Column >= _width)
                break;

            if (cell.Column > column)
            {
                sb.Append(' ', cell.Column - column);
                column = cell.Column;
            }

            if (column + cell.Width > _width)
                break;

            if (!string.Equals(cell.Style, currentStyle, StringComparison.Ordinal))
            {
                if (currentStyle.Length > 0)
                    sb.Append(Ansi.Reset);
                if (cell.Style.Length > 0)
                    sb.Append(cell.Style);
                currentStyle = cell.Style;
            }

            sb.Append(cell.Text);
            column += cell.Width;
        }

        if (currentStyle.Length > 0)
            sb.Append(Ansi.Reset);

        return sb.ToString();
    }

    /// <summary>
    /// Repaints the transcript area from the virtual history, honouring the current scroll
    /// offset. When at the live bottom it also re-saves the output cursor position so
    /// subsequent streaming writes continue from the right cell.
    /// </summary>
    private void PaintOutputLocked()
    {
        if (_regionBottom <= 0)
            return;

        var visible = _regionBottom;
        var total = _history.Count;
        var maxOffset = Math.Max(0, total - visible);
        _scrollOffset = Math.Clamp(_scrollOffset, 0, maxOffset);

        var end = total - _scrollOffset;
        var start = Math.Max(0, end - visible);
        var count = Math.Max(0, end - start);
        var topBlank = visible - count;

        var sb = new StringBuilder(visible * 16 + 64);
        sb.Append(Ansi.SynchronizedUpdateBegin);

        for (var screenRow = 0; screenRow < visible; screenRow++)
        {
            sb.Append($"\x1b[{screenRow + 1};1H");
            sb.Append(Ansi.ClearToEndOfLine);

            var historyIndex = start + screenRow - topBlank;
            if (historyIndex >= start && historyIndex < end && historyIndex < total)
                sb.Append(RenderRow(_history[historyIndex]));
        }

        if (_scrollOffset == 0)
        {
            var cursorScreenRow = Math.Clamp(visible - end + 1 + _vCursorRow, 1, visible);
            var cursorColumn = Math.Clamp(_vCursorColumn + 1, 1, Math.Max(1, _width));
            sb.Append($"\x1b[{cursorScreenRow};{cursorColumn}H");
            sb.Append(Ansi.SaveCursor);
            _outputCursorSaved = true;
        }

        if (_hasInputCaret)
            sb.Append($"\x1b[{_caretRow};{_caretColumn}H");

        sb.Append(Ansi.SynchronizedUpdateEnd);
        _raw.Write(sb.ToString());
        _raw.Flush();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            if (_active)
            {
                _active = false;
                _raw.Write(BuildDeactivateSequence());
                _raw.Flush();
                RestoreInputMode();
            }

            _disposed = true;
        }
    }

    private sealed class ScreenWriter : TextWriter
    {
        private readonly TerminalScreen _owner;

        public ScreenWriter(TerminalScreen owner) => _owner = owner;

        public override Encoding Encoding => _owner._raw.Encoding;

        public override void Write(char value) => _owner.WriteOutput(value.ToString());

        public override void Write(string? value)
        {
            if (!string.IsNullOrEmpty(value))
                _owner.WriteOutput(value);
        }

        public override void Flush() => _owner.Flush();
    }
}
