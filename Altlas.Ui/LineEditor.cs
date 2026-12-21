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
/// Footer shown below the fixed input box in the full-screen layout: the working directory
/// on its first row, then the model/context summary on the left and a short key hint on
/// the right.
/// </summary>
public sealed record PromptFooter(string WorkingDirectory, string Status, string Hint);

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
/// A small line editor: history recall, Tab completion, word/line editing keys, multiline
/// paste and a redraw-on-every-keystroke loop. Falls back to plain
/// <see cref="Console.ReadLine"/> when standard input is not a terminal, so piped input
/// keeps working.
/// </summary>
public sealed class LineEditor : IDisposable, IPrompt
{
    private const int PollMilliseconds = 15;
    private const int PasteCollapseLineThreshold = 5;

    private readonly ConsoleCapabilities _capabilities;
    private readonly Theme _theme;
    private readonly TextWriter _out;
    private readonly HistoryStore? _history;
    private readonly IConsoleInput _input;

    private readonly List<EditCell> _buffer = new();
    private int _cursor;
    private int _historyIndex;
    private string _draft = string.Empty;
    private bool _disposed;
    private TerminalScreen? _screen;

    // Keys consumed while looking ahead for an escape sequence, pushed back in order.
    private readonly Stack<ConsoleKeyInfo> _pendingKeys = new();

    // One editor instance is shared by the REPL and modal prompts (approval/questions).
    // Modal prompts preempt an active normal read; the normal caller resumes its draft.
    private readonly object _readGate = new();
    private bool _normalReading;
    private bool _modalPending;
    private bool _modalActive;

    private string? _lastFrameSignature;

    /// <summary>A single buffer unit: either one character or a collapsed large paste.</summary>
    private readonly struct EditCell
    {
        public char Char { get; init; }
        public string? PasteText { get; init; }
        public int PasteLines { get; init; }

        public bool IsPaste => PasteText is not null;

        public string Display => IsPaste ? $"[Pasted {PasteLines} lines]" : Char.ToString();
    }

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

    /// <summary>Provides the two footer rows drawn below the input box.</summary>
    public Func<PromptFooter>? FooterProvider { get; set; }

    /// <summary>
    /// Invoked when Ctrl+P is pressed at the prompt. The host cycles to the next model;
    /// the editor then repaints the prompt so the switch is visible without losing the
    /// half-typed line.
    /// </summary>
    public Action? CycleModelRequested { get; set; }

    /// <summary>
    /// Invoked when Escape is pressed during a running turn. Returning true means the key
    /// was consumed to interrupt the turn; returning false lets Escape cancel the edit line
    /// (the idle behaviour). Modal prompts never consult this hook.
    /// </summary>
    public Func<bool>? TurnInterruptRequested { get; set; }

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
    public string Draft => BufferText();

    /// <summary>
    /// Draft captured at the moment a read was interrupted. Safe to read even if a modal
    /// prompt preempts the editor immediately after the normal read returns.
    /// </summary>
    public string InterruptedDraft { get; private set; } = string.Empty;

    /// <summary>
    /// True while a line is being read (including an approval prompt asked from inside a
    /// running tool).
    /// </summary>
    public bool IsReading { get; private set; }

    /// <summary>Attaches the full-screen terminal layout. The input box is drawn immediately.</summary>
    public void AttachScreen(TerminalScreen screen)
    {
        _screen = screen;
        _lastFrameSignature = null;
        if (screen.IsActive)
            Draw(_theme.Prompt);
    }

    LineRead IPrompt.Read(string prompt, Func<string, IEnumerable<string>>? complete, string? initialText) =>
        Read(prompt, complete, initialText);

    /// <summary>Reads one line. Returns <see cref="LineReadStatus.Eof"/> at end of input.</summary>
    /// <param name="prompt">Prompt text (ANSI or plain); its visible length is used for cursor math.</param>
    /// <param name="complete">Optional Tab-completion source, given the word under the cursor.</param>
    /// <param name="initialText">Pre-filled text (used for re-running the previous input).</param>
    /// <param name="ignoreWake">
    /// When true, the read is a modal prompt: background notifications do not interrupt it
    /// and it preempts the REPL's ordinary edit session so approval/question input always
    /// has priority.
    /// </param>
    public LineRead Read(
        string prompt,
        Func<string, IEnumerable<string>>? complete = null,
        string? initialText = null,
        bool ignoreWake = false)
    {
        if (!Interactive)
            return ReadPlain();

        var modal = ignoreWake;

        if (!modal)
        {
            lock (_readGate)
            {
                while (_modalPending || _modalActive)
                {
                    Monitor.Wait(_readGate, PollMilliseconds);
                    if (CancelRequested?.Invoke() == true)
                        return new LineRead(LineReadStatus.Cancelled, string.Empty);
                }

                _normalReading = true;
            }
        }
        else
        {
            lock (_readGate)
            {
                _modalPending = true;
                Monitor.PulseAll(_readGate);
                while (_normalReading || _modalActive)
                    Monitor.Wait(_readGate, PollMilliseconds);

                _modalPending = false;
                _modalActive = true;
            }
        }

        IsReading = true;
        try
        {
            _buffer.Clear();
            if (!string.IsNullOrEmpty(initialText))
                InsertPlainText(0, initialText);
            _cursor = _buffer.Count;
            _historyIndex = _history?.Entries.Count ?? 0;
            _draft = string.Empty;
            Notice = null;
            _lastFrameSignature = null;
            _pendingKeys.Clear();

            while (true)
            {
                if (!modal && ModalPendingOrActive())
                {
                    InterruptedDraft = BufferText();
                    return new LineRead(LineReadStatus.Interrupted, string.Empty);
                }

                Draw(prompt);

                if (CancelRequested?.Invoke() == true)
                {
                    ClearForCancel(prompt);
                    return new LineRead(LineReadStatus.Cancelled, string.Empty);
                }

                if (!ignoreWake && WakeRequested?.Invoke() == true)
                {
                    // Leave the buffer intact so the caller can resume the draft after
                    // handling the event that woke us. Snapshot it too, because a modal
                    // prompt may preempt and reset the buffer immediately.
                    InterruptedDraft = BufferText();
                    return new LineRead(LineReadStatus.Interrupted, string.Empty);
                }

                if (!AnyKeyAvailable)
                {
                    _input.Delay(PollMilliseconds);
                    continue;
                }

                ConsoleKeyInfo key;
                try
                {
                    key = NextKey();
                }
                catch (IOException)
                {
                    return new LineRead(LineReadStatus.Eof, string.Empty);
                }

                // CSI sequences: bracketed paste, mouse wheel reporting, or an unknown
                // sequence preceded by Escape.
                if (IsEscapeKey(key) && TryReadCsiSequence(out var sequence, out var sequenceKeys))
                {
                    if (sequence == "[200~")
                    {
                        // Bracketed paste: ESC [ 200 ~ ... ESC [ 201 ~. The whole paste is
                        // inserted at once, preserving line breaks instead of submitting on
                        // the first one.
                        if (TryReadBracketedPaste(out var pasted))
                            InsertPasted(pasted);

                        continue;
                    }

                    if (sequence == "[201~")
                        continue;

                    if (TryParseMouseSequence(sequence, out var scrollDelta))
                    {
                        if (scrollDelta != 0)
                            _screen?.Scroll(scrollDelta);
                        continue;
                    }

                    if (TryMapCsiKey(sequence, out var mappedKey))
                    {
                        key = mappedKey;
                    }
                    else
                    {
                        PushBack(sequenceKeys);
                    }
                }

                if (IsEscapeKey(key) && key.Key != ConsoleKey.Escape)
                {
                    key = new ConsoleKeyInfo('\0', ConsoleKey.Escape,
                        key.Modifiers.HasFlag(ConsoleModifiers.Shift),
                        key.Modifiers.HasFlag(ConsoleModifiers.Alt),
                        key.Modifiers.HasFlag(ConsoleModifiers.Control));
                }

                var result = HandleKey(key, prompt, complete);
                if (result is not null)
                    return result.Value;
            }
        }
        finally
        {
            IsReading = false;
            lock (_readGate)
            {
                if (modal)
                    _modalActive = false;
                else
                    _normalReading = false;

                Monitor.PulseAll(_readGate);
            }
        }
    }

    /// <summary>
    /// True when keys can be read. <see cref="ConsoleCapabilities.Interactive"/> already
    /// accounts for redirected stdin, so an injected input source can override it in tests.
    /// </summary>
    public bool Interactive => _capabilities.Interactive;

    private bool UseScreen => _screen is { IsActive: true };

    private bool ModalPendingOrActive()
    {
        lock (_readGate)
            return _modalPending || _modalActive;
    }

    private bool AnyKeyAvailable => _pendingKeys.Count > 0 || _input.KeyAvailable;

    private ConsoleKeyInfo NextKey() =>
        _pendingKeys.Count > 0 ? _pendingKeys.Pop() : _input.ReadKey(intercept: true);

    private void PushBack(List<ConsoleKeyInfo> keys)
    {
        for (var i = keys.Count - 1; i >= 0; i--)
            _pendingKeys.Push(keys[i]);
    }

    private static bool IsEscapeKey(ConsoleKeyInfo key) =>
        key.Key == ConsoleKey.Escape || key.KeyChar == '\x1b';

    /// <summary>
    /// Consumes the characters of an escape sequence immediately following ESC. If the
    /// queued keys do not match (or there are none), the consumed keys are pushed back so
    /// they are processed normally.
    /// </summary>
    /// <summary>
    /// Reads a complete CSI sequence immediately following ESC (introducer <c>[</c> through
    /// the final byte). The sequence characters are captured in <paramref name="keys"/> so
    /// the caller can push them back if the sequence is not one this editor understands.
    /// </summary>
    private bool TryReadCsiSequence(out string sequence, out List<ConsoleKeyInfo> keys)
    {
        sequence = string.Empty;
        keys = new List<ConsoleKeyInfo>();

        if (!AnyKeyAvailable)
            return false;

        ConsoleKeyInfo first;
        try
        {
            first = NextKey();
        }
        catch (IOException)
        {
            return false;
        }

        keys.Add(first);
        if (first.KeyChar != '[')
        {
            PushBack(keys);
            return false;
        }

        var sb = new StringBuilder(8);
        sb.Append('[');

        while (true)
        {
            if (!AnyKeyAvailable)
            {
                PushBack(keys);
                keys = new List<ConsoleKeyInfo>();
                return false;
            }

            ConsoleKeyInfo next;
            try
            {
                next = NextKey();
            }
            catch (IOException)
            {
                PushBack(keys);
                keys = new List<ConsoleKeyInfo>();
                return false;
            }

            keys.Add(next);
            var ch = next.KeyChar;
            if (ch == '\0')
            {
                PushBack(keys);
                return false;
            }

            sb.Append(ch);

            if (ch is >= '@' and <= '~')
            {
                sequence = sb.ToString();
                return true;
            }

            if (sb.Length > 64)
            {
                PushBack(keys);
                return false;
            }
        }
    }

    /// <summary>
    /// Maps common CSI key sequences to their ConsoleKey equivalents. Needed on terminals
    /// where VT input delivers arrow/Home/End/Delete/Page keys as escape sequences instead
    /// of pre-decoded ConsoleKey values.
    /// </summary>
    private static bool TryMapCsiKey(string sequence, out ConsoleKeyInfo key)
    {
        key = default;
        if (sequence.Length < 2 || sequence[0] != '[')
            return false;

        var final = sequence[^1];
        ConsoleKey? mapped = final switch
        {
            'A' => ConsoleKey.UpArrow,
            'B' => ConsoleKey.DownArrow,
            'C' => ConsoleKey.RightArrow,
            'D' => ConsoleKey.LeftArrow,
            'H' => ConsoleKey.Home,
            'F' => ConsoleKey.End,
            _ => null,
        };

        if (mapped is null && final == '~')
        {
            var body = sequence[1..^1];
            var first = body.Split(';')[0];
            mapped = first switch
            {
                "1" or "7" => ConsoleKey.Home,
                "4" or "8" => ConsoleKey.End,
                "3" => ConsoleKey.Delete,
                "5" => ConsoleKey.PageUp,
                "6" => ConsoleKey.PageDown,
                _ => null,
            };
        }

        if (mapped is null)
            return false;

        key = new ConsoleKeyInfo('\0', mapped.Value, false, false, false);
        return true;
    }

    /// <summary>
    /// Recognises an SGR mouse report (<c>ESC[&lt;btn;x;yM</c>) and extracts a wheel scroll
    /// delta. Non-wheel mouse events are consumed too so their bytes never look like an
    /// escape key press.
    /// </summary>
    private static bool TryParseMouseSequence(string sequence, out int scrollDelta)
    {
        scrollDelta = 0;

        if (!sequence.StartsWith("[<", StringComparison.Ordinal) || sequence.Length < 5)
            return false;

        var final = sequence[^1];
        if (final is not ('M' or 'm'))
            return false;

        var body = sequence[2..^1];
        var parts = body.Split(';');
        if (parts.Length < 3 || !int.TryParse(parts[0], out var button))
            return true;

        if ((button & 64) != 0)
        {
            var direction = button & 3;
            if (direction == 0)
                scrollDelta = 3;   // wheel up: older output
            else if (direction == 1)
                scrollDelta = -3;  // wheel down: newer output
        }

        return true;
    }

    private bool TryConsumeEscapeSequence(string expected)
    {
        var taken = new List<ConsoleKeyInfo>(expected.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            if (!AnyKeyAvailable)
            {
                PushBack(taken);
                return false;
            }

            ConsoleKeyInfo key;
            try
            {
                key = NextKey();
            }
            catch (IOException)
            {
                PushBack(taken);
                return false;
            }

            taken.Add(key);

            if (key.Key == ConsoleKey.Escape || key.Key == ConsoleKey.Enter || key.KeyChar != expected[i])
            {
                PushBack(taken);
                return false;
            }
        }

        return true;
    }

    private bool TryReadBracketedPaste(out string text)
    {
        var sb = new StringBuilder();
        while (true)
        {
            if (!AnyKeyAvailable)
            {
                _input.Delay(PollMilliseconds);
                continue;
            }

            ConsoleKeyInfo key;
            try
            {
                key = NextKey();
            }
            catch (IOException)
            {
                text = sb.ToString();
                return true;
            }

            if (IsEscapeKey(key) && TryConsumeEscapeSequence("[201~"))
            {
                text = sb.ToString();
                return true;
            }

            if (key.Key == ConsoleKey.Enter || key.KeyChar is '\r' or '\n')
                sb.Append('\n');
            else if (key.KeyChar == '\t')
                sb.Append("    ");
            else if (key.KeyChar != '\0' && !char.IsControl(key.KeyChar) && key.KeyChar != '\x1b')
                sb.Append(key.KeyChar);
        }
    }

    private void InsertPasted(string pasted)
    {
        var text = pasted.Replace("\r\n", "\n").Replace('\r', '\n');
        if (text.EndsWith('\n'))
            text = text[..^1];

        if (text.Length == 0)
            return;

        var lineCount = 1;
        foreach (var c in text)
        {
            if (c == '\n')
                lineCount++;
        }

        if (lineCount > PasteCollapseLineThreshold)
        {
            _buffer.Insert(_cursor, new EditCell { PasteText = text, PasteLines = lineCount });
            _cursor++;
            return;
        }

        foreach (var c in text)
        {
            _buffer.Insert(_cursor, new EditCell { Char = c });
            _cursor++;
        }
    }

    // ------------------------------------------------------------------ keys

    /// <summary>
    /// With VT input enabled some consoles deliver common keys as raw control characters
    /// (Enter as CR, Backspace as DEL, Ctrl+P as 0x10) with ConsoleKey.NoName instead of
    /// a decoded ConsoleKey. Normalise those back to the keys the editor handles.
    /// </summary>
    private static ConsoleKeyInfo NormalizeKey(ConsoleKeyInfo key)
    {
        var shift = key.Modifiers.HasFlag(ConsoleModifiers.Shift);
        var alt = key.Modifiers.HasFlag(ConsoleModifiers.Alt);
        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);

        ConsoleKey? mapped = key.KeyChar switch
        {
            '\r' or '\n' => ConsoleKey.Enter,
            '\b' or '\x7f' => ConsoleKey.Backspace,
            '\t' => ConsoleKey.Tab,
            '\x04' => ConsoleKey.D,
            '\x0c' => ConsoleKey.L,
            '\x15' => ConsoleKey.U,
            '\x0b' => ConsoleKey.K,
            '\x17' => ConsoleKey.W,
            '\x10' => ConsoleKey.P,
            _ => null,
        };

        if (mapped is null)
            return key;

        if (mapped.Value is ConsoleKey.D or ConsoleKey.L or ConsoleKey.U or ConsoleKey.K or ConsoleKey.W or ConsoleKey.P)
            ctrl = true;

        return new ConsoleKeyInfo(key.KeyChar, mapped.Value, shift, alt, ctrl);
    }

    private LineRead? HandleKey(ConsoleKeyInfo key, string prompt, Func<string, IEnumerable<string>>? complete)
    {
        key = NormalizeKey(key);

        if (key.Key == ConsoleKey.Enter)
        {
            // Shift+Enter (or Alt+Enter) inserts a soft newline so the user can keep typing
            // on the next row and only submits when a bare Enter is pressed.
            if (key.Modifiers.HasFlag(ConsoleModifiers.Shift) || key.Modifiers.HasFlag(ConsoleModifiers.Alt))
            {
                InsertChar('\n');
                return null;
            }

            // A trailing backslash also continues the line: the newline is inserted instead
            // of submitting, and it is shown on its own row like Shift+Enter.
            if (_cursor == _buffer.Count && _cursor > 0 && IsChar(_buffer[_cursor - 1], '\\'))
            {
                _buffer.RemoveAt(_cursor - 1);
                _buffer.Insert(_cursor - 1, new EditCell { Char = '\n' });
                return null;
            }

            // Fallback for terminals without bracketed paste: a pasted multiline chunk
            // arrives as text + Enter + text, with the rest already queued in the input
            // buffer. Treat that Enter as a line break instead of an early submit. The
            // full-screen layout enables bracketed paste, so it never uses this path.
            if (!UseScreen &&
                !key.Modifiers.HasFlag(ConsoleModifiers.Control) &&
                _input is SystemConsoleInput &&
                AnyKeyAvailable)
            {
                InsertChar('\n');
                return null;
            }

            var text = BufferText();
            if (UseScreen)
            {
                _buffer.Clear();
                _cursor = 0;
                _historyIndex = _history?.Entries.Count ?? 0;
                _draft = string.Empty;
                Notice = null;
                Draw(prompt);
            }
            else
            {
                FinishBlock();
                _out.WriteLine();
                _out.Flush();
            }

            return new LineRead(LineReadStatus.Submitted, text);
        }

        if (key.Key == ConsoleKey.Escape)
        {
            if (!IsModalReading && TurnInterruptRequested?.Invoke() == true)
                return null;

            ClearForCancel(prompt);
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

        if (key.Key == ConsoleKey.PageUp)
        {
            _screen?.ScrollPage(1);
            return null;
        }

        if (key.Key == ConsoleKey.PageDown)
        {
            _screen?.ScrollPage(-1);
            return null;
        }

        if (key.Key == ConsoleKey.Tab)
        {
            Complete(prompt, complete);
            return null;
        }

        if (key.Key == ConsoleKey.D && key.Modifiers.HasFlag(ConsoleModifiers.Control))
        {
            if (_buffer.Count == 0)
            {
                if (!UseScreen)
                {
                    _out.WriteLine();
                    _out.Flush();
                }

                return new LineRead(LineReadStatus.Eof, string.Empty);
            }

            if (_cursor < _buffer.Count)
                _buffer.RemoveAt(_cursor);

            return null;
        }

        if (key.Key == ConsoleKey.L && key.Modifiers.HasFlag(ConsoleModifiers.Control))
        {
            if (UseScreen)
            {
                // In the full-screen layout clearing the terminal would also erase the
                // input box; force a repaint instead. Transcript rows stay in place.
                _lastFrameSignature = null;
            }
            else
            {
                _out.Write("\x1b[2J\x1b[H");
            }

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
            InsertChar(key.KeyChar);
            return null;
        }

        return null;
    }

    private bool IsModalReading => _modalActive;

    private void ClearForCancel(string prompt)
    {
        if (UseScreen)
        {
            _buffer.Clear();
            _cursor = 0;
            _draft = string.Empty;
            Notice = null;
            Draw(prompt);
        }
        else
        {
            ClearLine(prompt);
            _out.WriteLine();
            _out.Flush();
        }
    }

    private void InsertChar(char c)
    {
        _buffer.Insert(_cursor, new EditCell { Char = c });
        _cursor++;
    }

    private void InsertPlainText(int index, string text)
    {
        var cells = new List<EditCell>(text.Length);
        foreach (var c in text)
            cells.Add(new EditCell { Char = c });

        _buffer.InsertRange(index, cells);
    }

    private static bool IsChar(EditCell cell, char value) => !cell.IsPaste && cell.Char == value;

    private static bool IsWhiteSpace(EditCell cell) => !cell.IsPaste && char.IsWhiteSpace(cell.Char);

    private string BufferText()
    {
        var sb = new StringBuilder(_buffer.Count);
        foreach (var cell in _buffer)
        {
            if (cell.IsPaste)
                sb.Append(cell.PasteText);
            else
                sb.Append(cell.Char);
        }

        return sb.ToString();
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
                _draft = BufferText();

            _historyIndex--;
            SetBuffer(entries[_historyIndex]);
            return null;
        }

        if (_historyIndex >= entries.Count)
            return null;

        if (_historyIndex == entries.Count - 1)
            _draft = BufferText();

        _historyIndex++;
        SetBuffer(_historyIndex == entries.Count ? _draft : entries[_historyIndex]);
        return null;
    }

    private void SetBuffer(string value)
    {
        _buffer.Clear();
        InsertPlainText(0, value);
        _cursor = _buffer.Count;
    }

    private LineRead? DeletePreviousWord()
    {
        if (_cursor == 0)
            return null;

        var end = _cursor;
        var start = end;

        while (start > 0 && IsWhiteSpace(_buffer[start - 1]))
            start--;
        while (start > 0 && !IsWhiteSpace(_buffer[start - 1]))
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
        var wordText = BuildCellText(word.Start, word.Start + word.Length);
        var candidates = complete(wordText).ToList();
        if (candidates.Count == 0)
            return;

        if (candidates.Count == 1)
        {
            var replacement = candidates[0];
            _buffer.RemoveRange(word.Start, word.Length);
            InsertPlainText(word.Start, replacement);
            _cursor = word.Start + replacement.Length;

            // Commands benefit from an automatic space; paths do not.
            if (word.Start == 0 && !replacement.EndsWith(' '))
                InsertChar(' ');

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
        while (start > 0 && !IsWhiteSpace(_buffer[start - 1]))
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

        if (UseScreen && _screen is { } screen)
        {
            DrawOnScreen(screen, layout);
            return;
        }

        var rows = new List<string>(layout.Rows);
        var caretRow = layout.CaretRow;

        // A transient notice sits on its own row above the prompt. It is part of the
        // block so every redraw rewrites the same row instead of appending a new one.
        if (!string.IsNullOrEmpty(Notice))
        {
            var noticeText = ClipToWidth(Notice, CurrentWidth);
            rows.Insert(0, _capabilities.Ansi ? Ansi.Cyan(noticeText) : noticeText);
            caretRow++;
        }

        var rowCount = rows.Count;
        var sb = new StringBuilder();

        // Return to the top of the block so every row can be repainted in place.
        if (_caretRow > 0)
            sb.Append($"\x1b[{_caretRow}A");

        for (var i = 0; i < rowCount; i++)
        {
            sb.Append('\r');
            sb.Append(Ansi.ClearToEndOfLine);
            sb.Append(rows[i]);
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
        if (caretRow > 0)
            sb.Append($"\x1b[{caretRow}B");
        if (layout.CaretColumn > 0)
            sb.Append($"\x1b[{layout.CaretColumn + 1}G");

        _out.Write(sb.ToString());
        _out.Flush();

        _drawnRows = rowCount;
        _caretRow = caretRow;
    }

    private void DrawOnScreen(TerminalScreen screen, BlockLayout layout)
    {
        var width = screen.Width;
        var noticeRows = 0;
        var rows = new List<string>();

        if (!string.IsNullOrEmpty(Notice))
        {
            var noticeText = ClipToWidth(Notice, width);
            rows.Add(_capabilities.Ansi ? Ansi.Cyan(noticeText) : noticeText);
            noticeRows = 1;
        }

        var content = new List<string>(layout.Rows);
        var caretRow = layout.CaretRow;
        var maxContent = Math.Max(1, screen.Height - 5 - noticeRows);
        if (content.Count > maxContent)
        {
            var first = Math.Clamp(caretRow - maxContent + 1, 0, content.Count - maxContent);
            content = content.GetRange(first, maxContent);
            caretRow -= first;
        }

        var borderText = new string(_theme.Horizontal, Math.Max(1, width));
        var border = _capabilities.Ansi ? Ansi.Cyan(borderText) : borderText;

        rows.Add(border);
        rows.AddRange(content);
        rows.Add(border);

        // Footer sits below the bottom border: working directory, then model status on the
        // left and the compact key hint right-aligned.
        var footer = FooterProvider?.Invoke() ?? new PromptFooter(string.Empty, string.Empty, string.Empty);
        var directoryText = ClipToWidth(footer.WorkingDirectory ?? string.Empty, width);
        rows.Add(_capabilities.Ansi ? Ansi.Gray(directoryText) : directoryText);
        rows.Add(BuildNarrowFooterRow(footer.Status ?? string.Empty, footer.Hint ?? string.Empty, width));

        // Border sits above the content rows.
        caretRow += noticeRows + 1;

        var signature = string.Join('\u0001', rows) +
                        $"|{caretRow}|{layout.CaretColumn}|{width}|{screen.Height}";
        if (signature == _lastFrameSignature)
            return;

        _lastFrameSignature = signature;
        screen.DrawFrame(rows, caretRow, layout.CaretColumn);

        _drawnRows = rows.Count;
        _caretRow = caretRow;
    }

    /// <summary>
    /// Joins the footer's left status and right hint on one row, with the hint pinned to the
    /// right edge. The hint is shortened first when the row is too narrow.
    /// </summary>
    private string BuildNarrowFooterRow(string left, string right, int width)
    {
        var leftWidth = VisibleWidth(left);
        var rightWidth = VisibleWidth(right);

        string combined;

        if (leftWidth >= width)
        {
            combined = ClipToWidth(left, width);
        }
        else if (leftWidth + 1 + rightWidth <= width)
        {
            combined = left + new string(' ', width - leftWidth - rightWidth) + right;
        }
        else
        {
            var room = Math.Max(0, width - leftWidth - 1);
            var clippedRight = ClipToWidth(right, room);
            combined = room > 0 ? left + " " + clippedRight : ClipToWidth(left, width);
        }

        return _capabilities.Ansi ? Ansi.Gray(combined) : combined;
    }

    private int CurrentWidth => UseScreen && _screen is { } screen
        ? Math.Max(1, screen.Width)
        : _capabilities.Width;

    /// <summary>
    /// Wraps the buffer into physical rows. The first row is prefixed with the prompt and
    /// so holds one fewer column of text; continuation rows use the full width. Real
    /// newlines (Shift+Enter / trailing backslash / pasted lines) split lines; long runs
    /// soft-wrap, preferring a space when one is near.
    /// </summary>
    private BlockLayout LayoutBlock(string prompt, string? status)
    {
        var width = Math.Max(1, CurrentWidth);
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
            if (i != _buffer.Count && !IsChar(_buffer[i], '\n'))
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

        return new BlockLayout(rows, caretRow, caretColumn);

        void WrapLogicalLine(int start, int end)
        {
            var promptPrefix = isFirst ? prompt : string.Empty;
            var promptLength = VisibleWidth(promptPrefix);
            var capacity = Math.Max(1, width - promptLength);
            var rowStart = start;
            var column = 0;
            var breakAfter = -1;   // cell index just past the last space in this row
            var promptOnRow = isFirst;   // only the block's first physical row shows the prompt

            for (var j = start; j < end; j++)
            {
                var cellWidth = WidthAt(j);

                // Wrap before adding a cell that would not fit on this row. Measuring
                // the width of the incoming cell matters: a wide (CJK) glyph needs two
                // columns and must not spill past the terminal edge.
                if (column > 0 && column + cellWidth > capacity)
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

                if (IsChar(_buffer[j], ' '))
                    breakAfter = j + 1;

                column += cellWidth;
            }

            // Caret resting at the end of this logical line.
            if (_cursor == end)
            {
                caretRow = rows.Count;
                caretColumn = column + (promptOnRow ? promptLength : 0);
            }

            rows.Add((promptOnRow ? prompt : string.Empty) + BuildText(rowStart, end));
        }

        string BuildText(int from, int to) => BuildCellText(from, to);

        // Terminal columns occupied by the cell at a buffer index. A paste placeholder is
        // measured as its displayed token; surrogate pairs are measured as one rune.
        int WidthAt(int index)
        {
            var cell = _buffer[index];
            if (cell.IsPaste)
                return DisplayWidth.Of(cell.Display);

            var c = cell.Char;
            if (char.IsLowSurrogate(c) && index > 0 && !_buffer[index - 1].IsPaste &&
                char.IsHighSurrogate(_buffer[index - 1].Char))
            {
                return 0;
            }

            if (char.IsHighSurrogate(c) && index + 1 < _buffer.Count && !_buffer[index + 1].IsPaste &&
                char.IsLowSurrogate(_buffer[index + 1].Char))
            {
                return DisplayWidth.Of(new Rune(c, _buffer[index + 1].Char));
            }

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

    private string BuildCellText(int from, int to)
    {
        var sb = new StringBuilder(to - from);
        for (var k = from; k < to; k++)
        {
            var cell = _buffer[k];
            if (cell.IsPaste)
                sb.Append(cell.Display);
            else if (cell.Char == '\n')
                sb.Append(Marker);
            else
                sb.Append(cell.Char);
        }

        return sb.ToString();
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
    /// In the full-screen layout the box is always visible and output goes above it, so
    /// this is a no-op there.
    /// </summary>
    public void ClearInputRow()
    {
        if (UseScreen)
            return;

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
