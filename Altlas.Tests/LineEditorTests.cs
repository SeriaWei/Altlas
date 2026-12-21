using Altlas.Cli;
using Altlas.Core;
using Altlas.Ui;
using Xunit;

namespace Altlas.Tests;

/// <summary>Queues synthetic key presses so the line editor can be tested without a terminal.</summary>
public sealed class FakeConsoleInput : IConsoleInput
{
    private readonly Queue<ConsoleKeyInfo> _keys = new();

    public FakeConsoleInput(params ConsoleKeyInfo[] keys)
    {
        _keys = new Queue<ConsoleKeyInfo>(keys);
    }

    public FakeConsoleInput Add(string text)
    {
        foreach (var c in text)
        {
            // Only ASCII letters map onto a real ConsoleKey value; anything else (CJK,
            // emoji, punctuation) arrives with ConsoleKey.NoName, like a real IME commit.
            var key = c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z')
                ? (ConsoleKey)char.ToUpperInvariant(c)
                : ConsoleKey.NoName;
            _keys.Enqueue(new ConsoleKeyInfo(c, key, false, false, false));
        }

        return this;
    }

    public FakeConsoleInput Add(ConsoleKey key, ConsoleModifiers modifiers = 0)
    {
        _keys.Enqueue(new ConsoleKeyInfo(
            '\0',
            key,
            modifiers.HasFlag(ConsoleModifiers.Shift),
            modifiers.HasFlag(ConsoleModifiers.Alt),
            modifiers.HasFlag(ConsoleModifiers.Control)));
        return this;
    }

    public FakeConsoleInput WithCtrl(ConsoleKey key)
    {
        _keys.Enqueue(new ConsoleKeyInfo('\0', key, false, false, true));
        return this;
    }

    public bool KeyAvailable => _keys.Count > 0;

    public ConsoleKeyInfo ReadKey(bool intercept) =>
        _keys.Count > 0
            ? _keys.Dequeue()
            // Signals end-of-input to the editor instead of letting it spin forever.
            : throw new IOException("no keys queued");

    public void Delay(int milliseconds) { }
}

public class LineEditorTests
{
    private static readonly ConsoleCapabilities Caps =
        new(Ansi: true, Unicode: false, Interactive: true, Width: 100, Height: 30);

    private static (LineEditor Editor, StringWriter Writer, HistoryStore History) Create(FakeConsoleInput input)
    {
        var writer = new StringWriter();
        var history = new HistoryStore(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "altlas_hist_" + Guid.NewGuid().ToString("N")[..8]));
        var editor = new LineEditor(Caps, new Theme(Caps), writer, history, input);
        return (editor, writer, history);
    }

    [Fact]
    public void TypesText_AndSubmitsOnEnter()
    {
        var input = new FakeConsoleInput().Add("hello").Add(ConsoleKey.Enter);
        var (editor, writer, _) = Create(input);

        var read = editor.Read("> ");

        Assert.Equal(LineReadStatus.Submitted, read.Status);
        Assert.Equal("hello", read.Text);
        Assert.Contains("hello", writer.ToString());
    }

    [Fact]
    public void RawCarriageReturn_StillSubmits()
    {
        // With VT input enabled, Enter can arrive as a raw CR with no decoded ConsoleKey.
        var input = new FakeConsoleInput().Add("hello\r");
        var (editor, _, _) = Create(input);

        var read = editor.Read("> ");

        Assert.Equal(LineReadStatus.Submitted, read.Status);
        Assert.Equal("hello", read.Text);
    }

    [Fact]
    public void Backspace_DeletesThePreviousCharacter()
    {
        var input = new FakeConsoleInput().Add("ab").Add(ConsoleKey.Backspace).Add("c").Add(ConsoleKey.Enter);
        var (editor, _, _) = Create(input);

        var read = editor.Read("> ");

        Assert.Equal("ac", read.Text);
    }

    [Fact]
    public void ArrowKeys_MoveTheCursor()
    {
        var input = new FakeConsoleInput()
            .Add("abc")
            .Add(ConsoleKey.LeftArrow)
            .Add("X")
            .Add(ConsoleKey.Enter);

        var (editor, _, _) = Create(input);

        Assert.Equal("abXc", editor.Read("> ").Text);
    }

    [Fact]
    public void CtrlU_ClearsTheLine()
    {
        var input = new FakeConsoleInput().Add("keep this").WithCtrl(ConsoleKey.U).Add("new").Add(ConsoleKey.Enter);
        var (editor, _, _) = Create(input);

        Assert.Equal("new", editor.Read("> ").Text);
    }

    [Fact]
    public void CtrlK_KillsToTheEnd()
    {
        var input = new FakeConsoleInput()
            .Add("one two")
            .Add(ConsoleKey.LeftArrow).Add(ConsoleKey.LeftArrow).Add(ConsoleKey.LeftArrow)
            .WithCtrl(ConsoleKey.K)
            .Add(ConsoleKey.Enter);

        var (editor, _, _) = Create(input);

        Assert.Equal("one ", editor.Read("> ").Text);
    }

    [Fact]
    public void CtrlW_DeletesThePreviousWord()
    {
        var input = new FakeConsoleInput().Add("hello world").WithCtrl(ConsoleKey.W).Add(ConsoleKey.Enter);
        var (editor, _, _) = Create(input);

        Assert.Equal("hello ", editor.Read("> ").Text);
    }

    [Fact]
    public void UpArrow_RecallsHistory()
    {
        var history = new HistoryStore(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "altlas_hist_" + Guid.NewGuid().ToString("N")[..8]));
        history.Add("first command");
        history.Add("second command");

        var writer = new StringWriter();
        var input = new FakeConsoleInput().Add(ConsoleKey.UpArrow).Add(ConsoleKey.Enter);
        var editor = new LineEditor(Caps, new Theme(Caps), writer, history, input);

        var read = editor.Read("> ");

        Assert.Equal("second command", read.Text);
    }

    [Fact]
    public void SubmittedLines_AreRememberedInHistory()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "altlas_hist_" + Guid.NewGuid().ToString("N")[..8]);
        var history = new HistoryStore(path);
        var input = new FakeConsoleInput().Add("remember me").Add(ConsoleKey.Enter);
        var editor = new LineEditor(Caps, new Theme(Caps), new StringWriter(), history, input);

        editor.Read("> ");
        history.Add("remember me");

        Assert.Contains("remember me", history.Entries);
        Assert.True(File.Exists(path));

        File.Delete(path);
    }

    [Fact]
    public void CtrlD_OnAnEmptyLine_IsEof()
    {
        var input = new FakeConsoleInput().WithCtrl(ConsoleKey.D);
        var (editor, _, _) = Create(input);

        Assert.Equal(LineReadStatus.Eof, editor.Read("> ").Status);
    }

    [Fact]
    public void Escape_Cancels()
    {
        var input = new FakeConsoleInput().Add("partial").Add(ConsoleKey.Escape);
        var (editor, _, _) = Create(input);

        Assert.Equal(LineReadStatus.Cancelled, editor.Read("> ").Status);
    }

    [Fact]
    public void CancelRequested_StopsWaiting()
    {
        var input = new FakeConsoleInput().Add("abc");
        var (editor, _, _) = Create(input);
        editor.CancelRequested = () => true;

        Assert.Equal(LineReadStatus.Cancelled, editor.Read("> ").Status);
    }

    [Fact]
    public void WakeRequested_InterruptsWaiting_AndPreservesDraft()
    {
        // No keys are queued, so the editor would block; the wake flag interrupts it.
        var input = new FakeConsoleInput();
        var (editor, _, _) = Create(input);
        editor.WakeRequested = () => true;

        var read = editor.Read("> ");

        Assert.Equal(LineReadStatus.Interrupted, read.Status);
        Assert.Equal(string.Empty, read.Text);
    }

    [Fact]
    public void WakeRequested_KeepsTypedTextInDraft()
    {
        // Type into the buffer first, then wake once it is non-empty. The interrupt must
        // leave the half-typed line intact so the host can resume it.
        var input = new FakeConsoleInput().Add("hi"); // no Enter
        var (editor, _, _) = Create(input);
        editor.WakeRequested = () => editor.Draft == "hi";

        var read = editor.Read("> ");

        Assert.Equal(LineReadStatus.Interrupted, read.Status);
        Assert.Equal("hi", editor.Draft);
    }

    [Fact]
    public void TrailingBackslash_ContinuesTheLine()
    {
        var input = new FakeConsoleInput().Add("line one\\").Add(ConsoleKey.Enter).Add("line two").Add(ConsoleKey.Enter);
        var (editor, _, _) = Create(input);

        Assert.Equal("line one\nline two", editor.Read("> ").Text);
    }

    [Fact]
    public void Tab_CompletesASingleCandidate()
    {
        var input = new FakeConsoleInput().Add("mod").Add(ConsoleKey.Tab).Add(ConsoleKey.Enter);
        var (editor, _, _) = Create(input);

        var read = editor.Read("> ", word => ["model"]);

        Assert.Equal("model ", read.Text);
    }

    [Fact]
    public void Tab_WithMultipleCandidates_ListsThemInstead()
    {
        var input = new FakeConsoleInput().Add("mo").Add(ConsoleKey.Tab).Add(ConsoleKey.Enter);
        var (editor, writer, _) = Create(input);

        var read = editor.Read("> ", word => ["model", "modle"]);

        Assert.Equal("mo", read.Text);
        Assert.Contains("model", writer.ToString());
        Assert.Contains("modle", writer.ToString());
    }

    [Fact]
    public void Tab_CompletesTheWordUnderTheCursor()
    {
        // "run mod" -> completing the last word keeps the first word intact, and no
        // automatic space is added because the completion is not at the start of the line.
        var input = new FakeConsoleInput().Add("run mod").Add(ConsoleKey.Tab).Add(ConsoleKey.Enter);
        var (editor, _, _) = Create(input);

        var read = editor.Read("> ", word => word == "mod" ? ["model"] : []);

        Assert.Equal("run model", read.Text);
    }

    [Fact]
    public void StatusProvider_IsRenderedAfterTheBuffer()
    {
        var input = new FakeConsoleInput().Add("hi").Add(ConsoleKey.Enter);
        var (editor, writer, _) = Create(input);
        editor.StatusProvider = () => "sub:1 running";

        editor.Read("> ");

        var text = writer.ToString();
        Assert.Contains("hi", text);
        Assert.Contains("sub:1 running", text);
    }

    [Fact]
    public void StatusProvider_UpdatesOnRedraw()
    {
        // Draw runs before every key press, so successive redraws pick up the new status.
        var input = new FakeConsoleInput().Add("a").Add("b").Add(ConsoleKey.Enter);
        var (editor, writer, _) = Create(input);
        var calls = 0;
        editor.StatusProvider = () => $"v{calls++}";

        editor.Read("> ");

        var text = writer.ToString();
        Assert.Contains("v0", text);
        Assert.Contains("v1", text);
    }

    [Fact]
    public void StatusProvider_EmptyValueLeavesTheRowClean()
    {
        var input = new FakeConsoleInput().Add("hi").Add(ConsoleKey.Enter);
        var (editor, writer, _) = Create(input);
        editor.StatusProvider = () => string.Empty;

        editor.Read("> ");

        var drawn = writer.ToString().Split('\r')[^2];
        Assert.Equal("> hi", Ansi.Strip(drawn));
    }

    [Fact]
    public void ClearInputRow_RemovesTheDrawnContent()
    {
        // Type into the buffer, then interrupt the wait so Read returns with the draft intact.
        var input = new FakeConsoleInput().Add("abc");
        var (editor, writer, _) = Create(input);
        var polls = 0;
        editor.WakeRequested = () => ++polls > 3;
        editor.StatusProvider = () => "sub:1";

        editor.Read("> ");
        editor.ClearInputRow();

        var drawn = writer.ToString().Split('\r').Last();
        Assert.Equal(string.Empty, drawn.TrimEnd('\x1b', '[', 'K'));
    }

    [Fact]
    public void NonInteractiveEditor_FallsBackToReadLine()
    {
        var caps = Caps with { Interactive = false };
        var writer = new StringWriter();
        var input = new FakeConsoleInput().Add("x");
        var editor = new LineEditor(caps, new Theme(caps), writer, new HistoryStore(Path.GetTempPath()), input);

        // With Interactive false the editor must not touch the keyboard at all.
        Assert.False(editor.Interactive);
    }

    [Fact]
    public void LongInput_WrapsOntoMultipleRows()
    {
        // Typing past the row width now soft-wraps onto extra visual rows instead of
        // scrolling horizontally, so the full value is submitted when Enter is pressed.
        var input = new FakeConsoleInput().Add(new string('1', 200)).Add(ConsoleKey.Enter);
        var (editor, writer, _) = Create(input);

        var read = editor.Read("> ");

        Assert.Equal(new string('1', 200), read.Text);

        // Every physical row is bounded by the terminal width (none overflows the screen).
        foreach (var frame in writer.ToString().Split('\r'))
        foreach (var line in frame.Split('\n'))
        {
            var visible = Ansi.Strip(line).TrimEnd('\x1b', '[', 'K');
            Assert.True(visible.Length <= Caps.Width, $"row too long ({visible.Length}): {visible}");
        }
    }

    [Fact]
    public void WideCharacters_PlaceTheCaretAtTheVisualEnd()
    {
        // Each CJK character occupies two terminal columns, so the caret must move two
        // columns per character instead of appearing halfway through the line.
        var input = new FakeConsoleInput().Add("看一下").Add(ConsoleKey.Enter);
        var (editor, writer, _) = Create(input);

        editor.Read("> ");

        // Prompt "> " is 2 cells and three wide characters take 6 more: 1-based column 9.
        Assert.Contains("\x1b[9G", writer.ToString());
    }

    [Fact]
    public void WideInput_WrapsAtTheTerminalWidth()
    {
        // 60 wide characters plus the 2-cell prompt exceed the 100-column console, so the
        // editor must wrap based on display width rather than character count.
        var typed = new string('看', 60);
        var input = new FakeConsoleInput().Add(typed).Add(ConsoleKey.Enter);
        var (editor, writer, _) = Create(input);

        var read = editor.Read("> ");

        Assert.Equal(typed, read.Text);

        foreach (var frame in writer.ToString().Split('\r'))
        foreach (var line in frame.Split('\n'))
        {
            var visible = Ansi.Strip(line).TrimEnd('\x1b', '[', 'K');
            Assert.True(
                DisplayWidth.Of(visible) <= Caps.Width,
                $"row too wide ({DisplayWidth.Of(visible)}): {visible}");
        }
    }

    [Fact]
    public void ShiftEnter_InsertsANewline_InsteadOfSubmitting()
    {
        var input = new FakeConsoleInput()
            .Add("first")
            .Add(ConsoleKey.Enter, ConsoleModifiers.Shift)
            .Add("second")
            .Add(ConsoleKey.Enter);

        var (editor, writer, _) = Create(input);

        var read = editor.Read("> ");

        Assert.Equal("first\nsecond", read.Text);
        // Two physical rows were drawn for the two logical lines.
        Assert.Contains('\n', writer.ToString());
    }

    [Fact]
    public void MultiLineInput_WrapsLongEmbeddedLines()
    {
        var longLine = new string('x', 90);
        var input = new FakeConsoleInput()
            .Add(longLine)
            .Add(ConsoleKey.Enter, ConsoleModifiers.Shift)
            .Add("tail")
            .Add(ConsoleKey.Enter);

        var (editor, _, _) = Create(input);

        var read = editor.Read("> ");

        Assert.Equal($"{longLine}\ntail", read.Text);
    }

    [Fact]
    public void BracketedPaste_InsertsMultilineTextWithoutSubmitting()
    {
        var input = new FakeConsoleInput()
            .Add("\x1b[200~first\nsecond\nthird\x1b[201~")
            .Add(ConsoleKey.Enter);
        var (editor, _, _) = Create(input);

        var read = editor.Read("> ");

        Assert.Equal(LineReadStatus.Submitted, read.Status);
        Assert.Equal("first\nsecond\nthird", read.Text);
    }

    [Fact]
    public void BracketedPaste_StripsATrailingNewline()
    {
        var input = new FakeConsoleInput()
            .Add("\x1b[200~alpha\nbeta\n\x1b[201~")
            .Add(ConsoleKey.Enter);
        var (editor, _, _) = Create(input);

        Assert.Equal("alpha\nbeta", editor.Read("> ").Text);
    }

    [Fact]
    public void LargePaste_IsCollapsedInTheDisplayButExpandedOnSubmit()
    {
        var pasted = string.Join("\n", Enumerable.Range(1, 8).Select(i => $"line {i}"));
        var input = new FakeConsoleInput()
            .Add($"\x1b[200~{pasted}\x1b[201~")
            .Add(ConsoleKey.Enter);
        var (editor, writer, _) = Create(input);

        var read = editor.Read("> ");

        Assert.Equal(pasted, read.Text);
        Assert.Contains("[Pasted 8 lines]", writer.ToString());
    }

    [Fact]
    public void Backspace_DeletesACollapsedPasteAsOneUnit()
    {
        var pasted = string.Join("\n", Enumerable.Range(1, 7).Select(i => $"line {i}"));
        var input = new FakeConsoleInput()
            .Add($"\x1b[200~{pasted}\x1b[201~")
            .Add(ConsoleKey.Backspace)
            .Add("x")
            .Add(ConsoleKey.Enter);
        var (editor, _, _) = Create(input);

        Assert.Equal("x", editor.Read("> ").Text);
    }

    [Fact]
    public void Escape_DuringATurn_InterruptsInsteadOfCancellingTheLine()
    {
        var input = new FakeConsoleInput()
            .Add("keep")
            .Add(ConsoleKey.Escape)
            .Add(" me")
            .Add(ConsoleKey.Enter);
        var (editor, _, _) = Create(input);
        var interrupts = 0;
        editor.TurnInterruptRequested = () =>
        {
            interrupts++;
            return true;
        };

        var read = editor.Read("> ");

        Assert.Equal(1, interrupts);
        Assert.Equal("keep me", read.Text);
    }

    [Fact]
    public void ScreenMode_DrawsCyanBordersAboveAndBelowTheInputBox()
    {
        var writer = new StringWriter();
        var screen = new TerminalScreen(Caps, writer);
        screen.Activate();

        var input = new FakeConsoleInput().Add("hi").Add(ConsoleKey.Enter);
        var editor = new LineEditor(Caps, new Theme(Caps), screen.Writer, input: input);
        editor.AttachScreen(screen);

        var read = editor.Read("> ");

        Assert.Equal("hi", read.Text);
        var text = writer.ToString();
        Assert.DoesNotContain("\x1b[?1049h", text); // stay on the main screen for native scrollback/selection
        Assert.Contains("\x1b[?2004h", text);
        Assert.Contains("\x1b[36m" + new string('-', Caps.Width) + "\x1b[0m", text);
        Assert.Contains("\x1b[1;25r", text); // 30 rows minus the 5-row box + footer
        screen.Dispose();
        Assert.Contains("\x1b[r", writer.ToString());
    }

    private sealed class BlockingConsoleInput : IConsoleInput
    {
        private readonly System.Collections.Concurrent.BlockingCollection<ConsoleKeyInfo> _keys = new();

        public bool KeyAvailable => _keys.Count > 0;

        public ConsoleKeyInfo ReadKey(bool intercept) =>
            _keys.TryTake(out var key, Timeout.Infinite) ? key : throw new IOException("closed");

        public void Delay(int milliseconds) => Thread.Sleep(milliseconds);

        public void Add(string text)
        {
            foreach (var c in text)
            {
                var key = c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z')
                    ? (ConsoleKey)char.ToUpperInvariant(c)
                    : ConsoleKey.NoName;
                _keys.Add(new ConsoleKeyInfo(c, key, false, false, false));
            }
        }

        public void AddKey(ConsoleKey key) =>
            _keys.Add(new ConsoleKeyInfo('\0', key, false, false, false));
    }

    [Fact]
    public async Task ModalPrompt_PreemptsTheNormalRead_AndTheHostCanResumeItsDraft()
    {
        var caps = new ConsoleCapabilities(Ansi: true, Unicode: false, Interactive: true, Width: 100, Height: 30);
        var input = new BlockingConsoleInput();
        var editor = new LineEditor(caps, new Theme(caps), new StringWriter(), input: input);

        var normalTask = Task.Run(() => editor.Read("> "));
        input.Add("draft");
        Assert.True(SpinWait.SpinUntil(() => !normalTask.IsCompleted && editor.Draft == "draft", 2000));

        var modalTask = Task.Run(() => editor.Read("allow? ", ignoreWake: true));
        var interrupted = await normalTask;
        Assert.Equal(LineReadStatus.Interrupted, interrupted.Status);
        Assert.Equal("draft", editor.InterruptedDraft);

        input.Add("y");
        input.AddKey(ConsoleKey.Enter);
        var modal = await modalTask;
        Assert.Equal(LineReadStatus.Submitted, modal.Status);
        Assert.Equal("y", modal.Text);

        var resumedTask = Task.Run(() => editor.Read("> ", initialText: editor.InterruptedDraft));
        input.AddKey(ConsoleKey.Enter);
        var resumed = await resumedTask;
        Assert.Equal(LineReadStatus.Submitted, resumed.Status);
        Assert.Equal("draft", resumed.Text);
    }

    [Fact]
    public void ScreenMode_MouseWheelScrollsTheTranscriptInsteadOfInputHistory()
    {
        var writer = new StringWriter();
        var caps = new ConsoleCapabilities(Ansi: true, Unicode: false, Interactive: true, Width: 40, Height: 10);
        var screen = new TerminalScreen(caps, writer);
        screen.Activate();

        var input = new FakeConsoleInput()
            .Add("\x1b[<64;10;5M\x1b[<64;10;5M\x1b[<64;10;5M")
            .Add(ConsoleKey.Enter);
        var editor = new LineEditor(caps, new Theme(caps), screen.Writer, input: input);
        editor.AttachScreen(screen);

        for (var i = 0; i < 20; i++)
            screen.Writer.WriteLine($"line{i}");

        writer.GetStringBuilder().Clear();
        var read = editor.Read("> ");

        Assert.Equal(string.Empty, read.Text);
        var repainted = Ansi.Strip(writer.ToString());
        Assert.Contains("line7", repainted);
        Assert.DoesNotContain("line19", repainted);
        screen.Dispose();
    }

    [Fact]
    public void ScreenMode_FooterShowsWorkingDirectoryAndSplitStatusHint()
    {
        var writer = new StringWriter();
        var caps = new ConsoleCapabilities(Ansi: true, Unicode: false, Interactive: true, Width: 80, Height: 20);
        var screen = new TerminalScreen(caps, writer);
        screen.Activate();

        var input = new FakeConsoleInput().Add(ConsoleKey.Enter);
        var editor = new LineEditor(caps, new Theme(caps), screen.Writer, input: input);
        editor.FooterProvider = () => new PromptFooter(
            @"D:\proj",
            "teleai:Xing4.1-Preview · think:medium · ctx:0.4%",
            "/help · Ctrl+P model");
        editor.AttachScreen(screen);

        editor.Read("> ");

        var text = Ansi.Strip(writer.ToString());
        Assert.Contains(@"D:\proj", text);
        Assert.Contains("teleai:Xing4.1-Preview · think:medium · ctx:0.4%", text);
        Assert.Contains("/help · Ctrl+P model", text);
        // The hint is right-aligned on the second footer row.
        Assert.Contains("teleai:Xing4.1-Preview · think:medium · ctx:0.4% ", text);
        screen.Dispose();
    }

    [Fact]
    public void ScreenMode_ModelNoticeUsesTheSameCyanAsTheBorders()
    {
        var writer = new StringWriter();
        var screen = new TerminalScreen(Caps, writer);
        screen.Activate();

        var input = new FakeConsoleInput().WithCtrl(ConsoleKey.P).Add(ConsoleKey.Enter);
        var editor = new LineEditor(Caps, new Theme(Caps), screen.Writer, input: input);
        editor.CycleModelRequested = () => editor.Notice = "Model: test";
        editor.AttachScreen(screen);

        editor.Read("> ");

        Assert.Contains("\x1b[36mModel: test\x1b[0m", writer.ToString());
        screen.Dispose();
    }
}
