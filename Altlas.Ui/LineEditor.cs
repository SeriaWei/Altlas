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
    /// The text currently in the edit buffer. Used to preserve a half-typed line when
    /// the wait is interrupted by <see cref="WakeRequested"/>: the host reads this, then
    /// passes it back as <c>initialText</c> on the next call.
    /// </summary>
    public string Draft => new(_buffer.ToArray());

    /// <summary>Reads one line. Returns <see cref="LineReadStatus.Eof"/> at end of input.</summary>
    /// <param name="prompt">Prompt text (ANSI or plain); its visible length is used for cursor math.</param>
    /// <param name="complete">Optional Tab-completion source, given the word under the cursor.</param>
    /// <param name="initialText">Pre-filled text (used for re-running the previous input).</param>
    public LineRead Read(string prompt, Func<string, IEnumerable<string>>? complete = null, string? initialText = null)
    {
        if (!Interactive)
            return ReadPlain();

        _buffer.Clear();
        if (!string.IsNullOrEmpty(initialText))
            _buffer.AddRange(initialText);
        _cursor = _buffer.Count;
        _historyIndex = _history?.Entries.Count ?? 0;
        _draft = string.Empty;

        while (true)
        {
            Draw(prompt);

            if (CancelRequested?.Invoke() == true)
            {
                ClearLine(prompt);
                _out.WriteLine();
                return new LineRead(LineReadStatus.Cancelled, string.Empty);
            }

            if (WakeRequested?.Invoke() == true)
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
            // A trailing backslash continues the line: multi-line prompts stay on one
            // visual row, with the newline shown as a marker.
            if (_cursor == _buffer.Count && _cursor > 0 && _buffer[_cursor - 1] == '\\')
            {
                _buffer.RemoveAt(_cursor - 1);
                _buffer.Insert(_cursor - 1, '\n');
                return null;
            }

            var text = new string(_buffer.ToArray());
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

    private void Draw(string prompt)
    {
        var text = VisualText();

        var sb = new StringBuilder();
        sb.Append('\r');
        sb.Append(prompt);
        sb.Append(StyledVisualText(text));

        var status = StatusProvider?.Invoke();
        if (!string.IsNullOrEmpty(status))
            sb.Append(_capabilities.Ansi ? Ansi.Dim($" {status}") : $" {status}");

        sb.Append(Ansi.ClearToEndOfLine);

        // The terminal now sits past the last character; step back to the caret.
        // Only the buffer counts here - the prompt is already to the left of it,
        // including it would park the caret on top of the prompt glyph.
        var fromEnd = VisualLength - VisualCursor;
        if (fromEnd > 0)
            sb.Append($"\x1b[{fromEnd}D");

        _out.Write(sb.ToString());
        _out.Flush();
    }

    /// <summary>Clears the edit row and moves the caret to the start of the line.</summary>
    private void ClearLine(string prompt)
    {
        _ = prompt;
        ClearInputRow();
    }

    /// <summary>
    /// Clears the row the input is drawn on without advancing to a new line. Call this
    /// before writing output from outside the editor (e.g. a background-task notification)
    /// so the text does not get glued onto the half-typed prompt.
    /// </summary>
    public void ClearInputRow()
    {
        _out.Write($"\r{Ansi.ClearToEndOfLine}");
        _out.Flush();
    }

    /// <summary>Newline marker, so the edit row stays a single visual line.</summary>
    private string Marker => _theme.Unicode ? "\u23ce" : "\\n";

    private string VisualText()
    {
        if (_buffer.Count == 0)
            return string.Empty;

        var marker = Marker;
        var sb = new StringBuilder(_buffer.Count + 4);

        foreach (var c in _buffer)
            sb.Append(c == '\n' ? marker : c.ToString());

        return sb.ToString();
    }

    private string StyledVisualText(string text) =>
        text.Length > 0 && _capabilities.Ansi ? Ansi.Gray(text) : text;

    /// <summary>Visible width of the whole buffer (a newline marker may be wider than one char).</summary>
    private int VisualLength
    {
        get
        {
            var marker = Marker;
            var width = 0;

            foreach (var c in _buffer)
                width += c == '\n' ? marker.Length : 1;

            return width;
        }
    }

    /// <summary>Visible position of the caret inside the buffer.</summary>
    private int VisualCursor
    {
        get
        {
            var marker = Marker;
            var width = 0;

            for (var i = 0; i < _cursor; i++)
                width += _buffer[i] == '\n' ? marker.Length : 1;

            return width;
        }
    }

    private LineRead ReadPlain()
    {
        _out.Write(_theme.Prompt);
        _out.Flush();

        var line = Console.ReadLine();
        _out.WriteLine();

        return line is null
            ? new LineRead(LineReadStatus.Eof, string.Empty)
            : new LineRead(LineReadStatus.Submitted, line);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _out.Flush();
    }
}