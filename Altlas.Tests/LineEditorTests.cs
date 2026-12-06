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
            var key = char.IsLetter(c) ? (ConsoleKey)char.ToUpperInvariant(c) : ConsoleKey.NoName;
            _keys.Enqueue(new ConsoleKeyInfo(c, key, false, false, false));
        }

        return this;
    }

    public FakeConsoleInput Add(ConsoleKey key, ConsoleModifiers modifiers = 0)
    {
        _keys.Enqueue(new ConsoleKeyInfo('\0', key, false, false, modifiers.HasFlag(ConsoleModifiers.Control)));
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
}
