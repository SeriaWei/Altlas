using System.Text;

namespace Altlas.Ui;

/// <summary>How a <see cref="LineEditor.Read"/> call ended.</summary>
public enum LineReadStatus
{
    /// <summary>Enter was pressed and the line was submitted.</summary>
    Submitted,

    /// <summary>Ctrl+C (or Escape) was pressed; no line was produced.</summary>
    Cancelled,

    /// <summary>End of input (Ctrl+D on an empty line, or redirected stdin exhausted).</summary>
    Eof,

    /// <summary>
    /// The wait was interrupted by the host (e.g. a background subagent finished) so the
    /// caller can process pending events. No line was produced.
    /// </summary>
    Interrupted,
}

/// <summary>Result of one edit session.</summary>
public readonly record struct LineRead(LineReadStatus Status, string Text);

/// <summary>
/// Keyboard input abstraction. Production code uses <see cref="SystemConsoleInput"/>;
/// tests queue synthetic key presses.
/// </summary>
public interface IConsoleInput
{
    /// <summary>True when a key is waiting.</summary>
    bool KeyAvailable { get; }

    /// <summary>Reads one key, optionally suppressing the echo.</summary>
    ConsoleKeyInfo ReadKey(bool intercept);

    /// <summary>Sleeps between polls so a busy loop never spins.</summary>
    void Delay(int milliseconds);
}

/// <summary>Default input source backed by <see cref="Console"/>.</summary>
public sealed class SystemConsoleInput : IConsoleInput
{
    public bool KeyAvailable => Console.KeyAvailable;

    public ConsoleKeyInfo ReadKey(bool intercept) => Console.ReadKey(intercept);

    public void Delay(int milliseconds) => Thread.Sleep(milliseconds);
}

/// <summary>Reads a line of input with an optional completion source.</summary>
public interface IPrompt
{
    LineRead Read(string prompt, Func<string, IEnumerable<string>>? complete = null, string? initialText = null);
}

/// <summary>
/// A small line editor: history recall, Tab completion, word/line editing keys and a
/// redraw-on-every-keystroke loop. Falls back to plain <see cref="Console.ReadLine"/>
/// when standard input is not a terminal, so piped input keeps working.
/// </summary>
public sealed class LineEditor : IDisposable, IPrompt
{
    private const int PollMilliseconds = 15;

    private readonly ConsoleCapabilities _capabilities;
    private readonly Theme _theme;
    private readonly TextWriter _out;
    private readonly HistoryStore? _history;
    private readonly IConsoleInput _input;

    private readonly List<char> _buffer = new();
    private int _cursor;
    private int _historyIndex;
    private string _draft = string.Empty;
    private bool _disposed;

    public LineEditor(
        ConsoleCapabilities capabilities,
        Theme theme,
        TextWriter? output = null,
        HistoryStore? history = null,
        IConsoleInput? input = null)
    {
        _capabilities = capabilities;
        _theme = theme;
        _out = output ?? Console.Out;
        _history = history;
        _input = input ?? new SystemConsoleInput();
    }

    /// <summary>Set by the host when Ctrl+C was pressed while waiting for input.</summary>
    public Func<bool>? CancelRequested { get; set; }

    /// <summary>
    /// Set by the host to interrupt the wait when an out-of-band event needs processing
    /// (for example a background subagent completing). Checked once per poll.
    /// </summary>
    public Func<bool>? WakeRequested { get; set; }

    /// <summary>
    /// Provides the live status suffix shown after the input buffer (e.g. how many background
    /// subagents and commands are still running). Invoked on every redraw - the edit loop
    /// repaints the row several times a second - so the indicator updates without any extra
    /// polling. Return an empty string when there is nothing to report.
    /// </summary>
    public Func<string>? StatusProvider { get; set; }

    /// <summary>
    /// Invoked when Ctrl+P is pressed at the prompt. The host cycles to the next model;
    /// the editor then repaints the prompt so the switch is visible without losing the
    /// half-typed line.
    /// </summary>
    public Action? CycleModelRequested { get; set; }

    /// <summary>
    /// A transient single-line notice drawn just above the prompt. It is repainted in place
    /// on every redraw, so repeated updates (e.g. cycling models with Ctrl+P) reuse the same
    /// row instead of scrolling a new line each time. Cleared when a new prompt is started.
    /// </summary>
    public string? Notice { get; set; }

    /// <summary>
    /// The text currently in the edit buffer. Used to preserve a half-typed line when
    /// the wait is interrupted by <see cref="WakeRequested"/>: the host reads this, then
    /// passes it back as <c>initialText</c> on the next call.
    /// </summary>
    public string Draft => new(_buffer.ToArray());

    /// <summary>
    /// True while a line is being read (including an approval prompt asked from inside a
    /// running tool). The REPL's ESC monitor checks this so it does not steal keys from a
    /// prompt that is not its own.
    /// </summary>
    public bool IsReading { get; private set; }

    LineRead IPrompt.Read(string prompt, Func<string, IEnumerable<string>>? complete, string? initialText) =>
        Read(prompt, complete, initialText);

    /// <summary>Reads one line. Returns <see cref="LineReadStatus.Eof"/> at end of input.</summary>
    /// <param name="prompt">Prompt text (ANSI or plain); its visible length is used for cursor math.</param>
    /// <param name="complete">Optional Tab-completion source, given the word under the cursor.</param>
    /// <param name="initialText">Pre-filled text (used for re-running the previous input).</param>
    /// <param name="ignoreWake">
    /// When true, background notifications do not interrupt the read. Used for modal
    /// prompts such as command approval, where a half-answered question must not vanish.
    /// </param>
    public LineRead Read(
        string prompt,
        Func<string, IEnumerable<string>>? complete = null,
        string? initialText = null,
        bool ignoreWake = false)
    {
        if (!Interactive)
            return ReadPlain();

        IsReading = true;
        try
        {
            _buffer.Clear();
            if (!string.IsNullOrEmpty(initialText))
                _buffer.AddRange(initialText);
            _cursor = _buffer.Count;
            _historyIndex = _history?.Entries.Count ?? 0;
            _draft = string.Empty;
            Notice = null;

            while (true)
            {
                Draw(prompt);

                if (CancelRequested?.Invoke() == true)
                {
                    ClearLine(prompt);
                    _out.WriteLine();
                    return new LineRead(LineReadStatus.Cancelled, string.Empty);
                }

                if (!ignoreWake && WakeRequested?.Invoke() == true)
                {
                    // Leave the buffer intact so the caller can resume the draft after
                    // handling the event that woke us.
                    return new LineRead(LineReadStatus.Interrupted, string.Empty);
                }

                if (!_input.KeyAvailable)
                {
                    _input.Delay(PollMilliseconds);
                    continue;
                }

                ConsoleKeyInfo key;
                try
                {
                    key = _input.ReadKey(intercept: true);
                }
                catch (IOException)
                {
                    return new LineRead(LineReadStatus.Eof, string.Empty);
                }

                var result = HandleKey(key, prompt, complete);
                if (result is not null)
                    return result.Value;
            }
        }
        finally
        {
            IsReading = false;
        }
    }

    /// <summary>
    /// True when keys can be read. <see cref="ConsoleCapabilities.Interactive"/> already
    /// accounts for redirected stdin, so an injected input source can override it in tests.
    /// </summary>
    public bool Interactive => _capabilities.Interactive;

    // ------------------------------------------------------------------ keys

    private LineRead? HandleKey(ConsoleKeyInfo key, string prompt, Func<string, IEnumerable<string>>? complete)
    {
        if (key.Key == ConsoleKey.Enter)
        {
            // Shift+Enter (or Alt+Enter) inserts a soft newline so the user can keep typing
            // on the next row and only submits when a bare Enter is pressed.
            if (key.Modifiers.HasFlag(ConsoleModifiers.Shift) || key.Modifiers.HasFlag(ConsoleModifiers.Alt))
            {
                _buffer.Insert(_cursor, '\n');
                _cursor++;
                return null;
            }

            // A trailing backslash also continues the line: the newline is inserted instead
            // of submitting, and it is shown on its own row like Shift+Enter.
            if (_cursor == _buffer.Count && _cursor > 0 && _buffer[_cursor - 1] == '\\')
            {
                _buffer.RemoveAt(_cursor - 1);
                _buffer.Insert(_cursor - 1, '\n');
                return null;
            }

            var text = new string(_buffer.ToArray());
            FinishBlock();
            _out.WriteLine();
            _out.Flush();
            return new LineRead(LineReadStatus.Submitted, text);
        }

        if (key.Key == ConsoleKey.Escape)
        {
            ClearLine(prompt);
            _out.WriteLine();
            return new LineRead(LineReadStatus.Cancelled, string.Empty);
        }

        if (key.Key == ConsoleKey.Backspace)
        {
            if (_cursor > 0)
            {
                _buffer.RemoveAt(_cursor - 1);
                _cursor--;
            }

            return null;
        }

        if (key.Key == ConsoleKey.Delete)
        {
            if (_cursor < _buffer.Count)
                _buffer.RemoveAt(_cursor);

            return null;
        }

        if (key.Key == ConsoleKey.LeftArrow)
        {
            _cursor = Math.Max(0, _cursor - 1);
            return null;
        }

        if (key.Key == ConsoleKey.RightArrow)
        {
            _cursor = Math.Min(_buffer.Count, _cursor + 1);
            return null;
        }

        if (key.Key == ConsoleKey.Home)
        {
            _cursor = 0;
            return null;
        }

        if (key.Key == ConsoleKey.End)
        {
            _cursor = _buffer.Count;
            return null;
        }

        if (key.Key == ConsoleKey.UpArrow || key.Key == ConsoleKey.DownArrow)
            return NavigateHistory(key.Key == ConsoleKey.UpArrow);

        if (key.Key == ConsoleKey.Tab)
        {
            Complete(prompt, complete);
            return null;
        }

        if (key.Key == ConsoleKey.D && key.Modifiers.HasFlag(ConsoleModifiers.Control))
        {
            if (_buffer.Count == 0)
            {
                _out.WriteLine();
                return new LineRead(LineReadStatus.Eof, string.Empty);
            }

            if (_cursor < _buffer.Count)
                _buffer.RemoveAt(_cursor);

            return null;
        }

        if (key.Key == ConsoleKey.L && key.Modifiers.HasFlag(ConsoleModifiers.Control))
        {
            _out.Write("\x1b[2J\x1b[H");
            return null;
        }

        if (key.Key == ConsoleKey.U && key.Modifiers.HasFlag(ConsoleModifiers.Control))
        {
            _buffer.RemoveRange(0, _cursor);
            _cursor = 0;
            return null;
        }

        if (key.Key == ConsoleKey.K && key.Modifiers.HasFlag(ConsoleModifiers.Control))
        {
            if (_cursor < _buffer.Count)
                _buffer.RemoveRange(_cursor, _buffer.Count - _cursor);
            return null;
        }

        if (key.Key == ConsoleKey.W && key.Modifiers.HasFlag(ConsoleModifiers.Control))
            return DeletePreviousWord();

        if (key.Key == ConsoleKey.P && key.Modifiers.HasFlag(ConsoleModifiers.Control))
        {
            CycleModelRequested?.Invoke();
            return null;
        }

        if (!char.IsControl(key.KeyChar) && key.KeyChar >= ' ')
        {
            _buffer.Insert(_cursor, key.KeyChar);
            _cursor++;
        }

        return null;
    }

    private LineRead? NavigateHistory(bool backwards)
    {
        var entries = _history?.Entries;
        if (entries is null || entries.Count == 0)
            return null;

        if (backwards)
        {
            if (_historyIndex == 0)
                return null;

            if (_historyIndex == entries.Count)
                _draft = new string(_buffer.ToArray());

            _historyIndex--;
            SetBuffer(entries[_historyIndex]);
            return null;
        }

        if (_historyIndex >= entries.Count)
            return null;

        if (_historyIndex == entries.Count - 1)
            _draft = new string(_buffer.ToArray());

        _historyIndex++;
        SetBuffer(_historyIndex == entries.Count ? _draft : entries[_historyIndex]);
        return null;
    }

    private void SetBuffer(string value)
    {
        _buffer.Clear();
        _buffer.AddRange(value);
        _cursor = _buffer.Count;
    }

    private LineRead? DeletePreviousWord()
    {
        if (_cursor == 0)
            return null;

        var end = _cursor;
        var start = end;

        while (start > 0 && char.IsWhiteSpace(_buffer[start - 1]))
            start--;
        while (start > 0 && !char.IsWhiteSpace(_buffer[start - 1]))
            start--;

        _buffer.RemoveRange(start, end - start);
        _cursor = start;
        return null;
    }

    private void Complete(string prompt, Func<string, IEnumerable<string>>? complete)
    {
        if (complete is null)
            return;

        var word = CurrentWord();
        var wordText = new string(_buffer.GetRange(word.Start, word.Length).ToArray());
        var candidates = complete(wordText).ToList();
        if (candidates.Count == 0)
            return;

        if (candidates.Count == 1)
        {
            var replacement = candidates[0];
            _buffer.RemoveRange(word.Start, word.Length);
            _buffer.InsertRange(word.Start, replacement);
            _cursor = word.Start + replacement.Length;

            // Commands benefit from an automatic space; paths do not.
            if (word.Start == 0 && !replacement.EndsWith(' '))
            {
                _buffer.Insert(_cursor, ' ');
                _cursor++;
            }

            return;
        }

        _out.WriteLine();
        foreach (var candidate in candidates)
            _out.WriteLine("  " + candidate);
        _out.Flush();
    }

    private (int Start, int Length) CurrentWord()
    {
        var start = _cursor;
        while (start > 0 && !char.IsWhiteSpace(_buffer[start - 1]))
            start--;

        return (start, _cursor - start);
    }

    // ---------------------------------------------------------------- drawing

    /// <summary>Row of the drawn block the terminal caret currently sits on.</summary>
    private int _caretRow;

    /// <summary>Number of physical rows the previous frame occupied.</summary>
    private int _drawnRows;

    /// <summary>
    /// The wrapped edit block: each physical row's text, the caret's row and its column
    /// within that row.
    /// </summary>
    private sealed record BlockLayout(IReadOnlyList<string> Rows, int CaretRow, int CaretColumn);

    private void Draw(string prompt)
    {
        var layout = LayoutBlock(prompt, StatusProvider?.Invoke());
        var rowCount = layout.Rows.Count;

        var sb = new StringBuilder();

        // Return to the top of the block so every row can be repainted in place.
        if (_caretRow > 0)
            sb.Append($"\x1b[{_caretRow}A");

        for (var i = 0; i < rowCount; i++)
        {
            sb.Append('\r');
            sb.Append(Ansi.ClearToEndOfLine);
            sb.Append(layout.Rows[i]);
            // Move down without scrolling (a bare '\n' at the bottom would scroll).
            if (i < rowCount - 1)
                sb.Append("\r\x1b[1B");
        }

        // When the block shrank, blank out the rows it used to occupy.
        for (var i = rowCount; i < _drawnRows; i++)
        {
            sb.Append("\r\x1b[1B");
            sb.Append('\r');
            sb.Append(Ansi.ClearToEndOfLine);
        }

        var bottom = Math.Max(rowCount, _drawnRows);
        // Back to the top of the block, then down to the caret's row and across to it.
        if (bottom > 1)
            sb.Append($"\x1b[{bottom - 1}A");
        if (layout.CaretRow > 0)
            sb.Append($"\x1b[{layout.CaretRow}B");
        if (layout.CaretColumn > 0)
            sb.Append($"\x1b[{layout.CaretColumn + 1}G");

        _out.Write(sb.ToString());
        _out.Flush();

        _drawnRows = rowCount;
        _caretRow = layout.CaretRow;
    }

    /// <summary>
    /// Wraps the buffer into physical rows. The first row is prefixed with the prompt and
    /// so holds one fewer column of text; continuation rows use the full width. Real
    /// newlines (Shift+Enter / trailing backslash) split lines; long runs soft-wrap,
    /// preferring a space when one is near.
    /// </summary>
    private BlockLayout LayoutBlock(string prompt, string? status)
    {
        var width = Math.Max(1, _capabilities.Width);
        var statusText = string.IsNullOrEmpty(status) ? string.Empty : $" {status}";
        var statusWidth = VisibleWidth(statusText);
        var marker = Marker;

        var rows = new List<string>();
        var caretRow = 0;
        var caretColumn = 0;
        var isFirst = true;

        // Split the buffer into logical lines on embedded newlines, then wrap each.
        var lineStart = 0;
        for (var i = 0; i <= _buffer.Count; i++)
        {
            if (i != _buffer.Count && _buffer[i] != '\n')
                continue;

            WrapLogicalLine(lineStart, i);
            lineStart = i + 1;
            isFirst = false;
        }

        if (rows.Count == 0)
            rows.Add(prompt);

        // The status rides on the block's final row when it fits.
        if (statusText.Length > 0 && rows.Count > 0)
        {
            var last = rows[^1];
            if (VisibleWidth(last) + statusWidth <= width)
                rows[^1] = last + (_capabilities.Ansi ? Ansi.Dim(statusText) : statusText);
        }

        // A transient notice sits on its own row above the prompt. It is part of the
        // block so every redraw rewrites the same row instead of appending a new one.
        if (!string.IsNullOrEmpty(Notice))
        {
            var noticeText = ClipToWidth(Notice, width);
            rows.Insert(0, _capabilities.Ansi ? Ansi.Cyan(noticeText) : noticeText);
            caretRow++;
        }

        return new BlockLayout(rows, caretRow, caretColumn);

        void WrapLogicalLine(int start, int end)
        {
            var promptPrefix = isFirst ? prompt : string.Empty;
            var promptLength = VisibleWidth(promptPrefix);
            var capacity = Math.Max(1, width - promptLength);
            var rowStart = start;
            var column = 0;
            var breakAfter = -1;   // buffer index just past the last space in this row
            var promptOnRow = isFirst;   // only the block's first physical row shows the prompt

            for (var j = start; j < end; j++)
            {
                var charWidth = WidthAt(j);

                // Wrap before adding a character that would not fit on this row. Measuring
                // the width of the incoming character matters: a wide (CJK) glyph needs two
                // columns and must not spill past the terminal edge.
                if (column > 0 && column + charWidth > capacity)
                {
                    var cut = breakAfter > rowStart ? breakAfter : j;
                    rows.Add((promptOnRow ? prompt : string.Empty) + BuildText(rowStart, cut));

                    rowStart = cut;
                    column = WidthBetween(cut, j);
                    capacity = width;
                    promptOnRow = false;
                    breakAfter = -1;
                }

                if (j == _cursor)
                {
                    caretRow = rows.Count;
                    caretColumn = column + (promptOnRow ? promptLength : 0);
                }

                if (_buffer[j] == ' ')
                    breakAfter = j + 1;

                column += charWidth;
            }

            // Caret resting at the end of this logical line.
            if (_cursor == end)
            {
                caretRow = rows.Count;
                caretColumn = column + (promptOnRow ? promptLength : 0);
            }

            rows.Add((promptOnRow ? prompt : string.Empty) + BuildText(rowStart, end));
        }

        string BuildText(int from, int to)
        {
            var sbText = new StringBuilder(to - from);
            for (var k = from; k < to; k++)
                sbText.Append(_buffer[k] == '\n' ? marker : _buffer[k].ToString());
            return sbText.ToString();
        }

        // Terminal columns occupied by the character starting at a buffer index. A
        // surrogate pair is measured as one rune; its low half takes no extra space.
        int WidthAt(int index)
        {
            var c = _buffer[index];
            if (char.IsLowSurrogate(c) && index > 0 && char.IsHighSurrogate(_buffer[index - 1]))
                return 0;
            if (char.IsHighSurrogate(c) && index + 1 < _buffer.Count && char.IsLowSurrogate(_buffer[index + 1]))
                return DisplayWidth.Of(new Rune(c, _buffer[index + 1]));
            if (char.IsSurrogate(c))
                return 0;
            return DisplayWidth.Of(new Rune(c));
        }

        int WidthBetween(int from, int to)
        {
            var total = 0;
            for (var k = from; k < to; k++)
                total += WidthAt(k);
            return total;
        }
    }

    /// <summary>
    /// Moves the caret to the row just below the drawn block and resets block tracking, so
    /// the caller's newline starts a fresh prompt cleanly rather than cutting through the
    /// middle of a wrapped block.
    /// </summary>
    private void FinishBlock()
    {
        if (_drawnRows > 1)
        {
            var down = (_drawnRows - 1) - _caretRow;
            if (down > 0)
                _out.Write($"\x1b[{down}B");
        }

        _out.Flush();
        _drawnRows = 0;
        _caretRow = 0;
    }

    /// <summary>Clears the edit rows and moves the caret to the start of the line.</summary>
    private void ClearLine(string prompt)
    {
        _ = prompt;
        ClearInputRow();
    }

    /// <summary>
    /// Erases every row the editor has drawn and returns the caret to the start of the
    /// prompt row. Call this before writing output from outside the editor (e.g. a
    /// background-task notification) so the text does not get glued onto the prompt.
    /// </summary>
    public void ClearInputRow()
    {
        var sb = new StringBuilder();
        if (_caretRow > 0)
            sb.Append($"\x1b[{_caretRow}A");

        for (var i = 0; i < _drawnRows; i++)
        {
            sb.Append('\r');
            sb.Append(Ansi.ClearToEndOfLine);
            if (i < _drawnRows - 1)
                sb.Append("\r\x1b[1B");
        }

        if (_drawnRows > 1)
            sb.Append($"\x1b[{_drawnRows - 1}A");
        sb.Append('\r');

        _out.Write(sb.ToString());
        _out.Flush();

        _drawnRows = 0;
        _caretRow = 0;
    }

    /// <summary>Newline marker shown where the buffer holds an embedded newline.</summary>
    private string Marker => _theme.Unicode ? "\u23ce" : "\\n";

    /// <summary>
    /// Number of terminal columns <paramref name="text"/> occupies once ANSI escape
    /// sequences are removed. Accounts for wide (CJK/emoji) characters so the prompt and
    /// status are measured the same way the terminal draws them.
    /// </summary>
    private static int VisibleWidth(string text) =>
        string.IsNullOrEmpty(text) ? 0 : DisplayWidth.Of(Ansi.Strip(text));

    /// <summary>Trims <paramref name="text"/> to at most <paramref name="width"/> columns.</summary>
    private static string ClipToWidth(string text, int width)
    {
        if (VisibleWidth(text) <= width)
            return text;

        var sb = new StringBuilder();
        var used = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var runeWidth = DisplayWidth.Of(rune);
            if (used + runeWidth > width)
                break;

            sb.Append(rune.ToString());
            used += runeWidth;
        }

        return sb.ToString();
    }

    private LineRead ReadPlain()
    {
        IsReading = true;
        try
        {
            _out.Write(_theme.Prompt);
            _out.Flush();

            var line = Console.ReadLine();
            _out.WriteLine();

            return line is null
                ? new LineRead(LineReadStatus.Eof, string.Empty)
                : new LineRead(LineReadStatus.Submitted, line);
        }
        finally
        {
            IsReading = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _out.Flush();
    }
}