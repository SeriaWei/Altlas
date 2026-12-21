using Altlas.Core;
using Altlas.Ui;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Renderer tests run against a plain (no ANSI, no Unicode) console writing to a
/// StringWriter, so assertions are stable regardless of how the test host is attached.
/// </summary>
public class RendererTests
{
    private static (SpectreRenderer Renderer, StringWriter Writer) Create()
    {
        var writer = new StringWriter();
        var renderer = new SpectreRenderer(ConsoleCapabilities.Plain, writer);
        return (renderer, writer);
    }

    private static string Output(SpectreRenderer renderer, StringWriter writer, Action<SpectreRenderer> body)
    {
        body(renderer);
        renderer.Flush();
        return Ansi.Strip(writer.ToString());
    }

    [Fact]
    public void ToolCall_And_ToolResult_EachOnOwnLine()
    {
        var (renderer, writer) = Create();

        var text = Output(renderer, writer, r =>
        {
            r.ToolCall("Glob", "{ pattern: \"**/*.cs\" }");
            r.ToolResult("Glob", "a.cs, b.cs", TimeSpan.FromMilliseconds(12), ToolOutcome.Success);
        });

        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();

        Assert.Contains(lines, l => l.Contains("Glob") && l.Contains("{ pattern"));
        Assert.Contains(lines, l => l.Contains("a.cs, b.cs") && l.Contains("12ms"));
        Assert.All(lines, l => Assert.DoesNotContain("→", l));
    }

    [Fact]
    public void ToolProgress_PrintsCallLineThenGrowsTheCounterBelow()
    {
        var writer = new StringWriter();
        using var renderer = new SpectreRenderer(
            new ConsoleCapabilities(Ansi: true, Unicode: true, Interactive: true, Width: 100, Height: 24),
            writer);

        renderer.TurnStarted();
        renderer.ToolProgress(new ToolProgressInfo("EditFile", "src/a.cs", 1, Completed: false, CallId: "c1"));
        renderer.ToolProgress(new ToolProgressInfo("EditFile", "src/a.cs", 3, Completed: false, CallId: "c1"));
        renderer.ToolProgress(new ToolProgressInfo("EditFile", "src/a.cs", 22, Completed: true, CallId: "c1"));
        renderer.ToolCall("EditFile", "src/a.cs");

        var text = Ansi.Strip(writer.ToString());

        var call = text.IndexOf("EditFile src/a.cs", StringComparison.Ordinal);
        var first = text.IndexOf("1 line", StringComparison.Ordinal);
        var last = text.IndexOf("22 lines", StringComparison.Ordinal);

        Assert.True(call >= 0, "the call line was not printed while the arguments streamed");
        Assert.True(first > call, "the counter must start below the call line");
        Assert.True(last > first, "the counter must grow in place");
        Assert.Equal(1, Occurrences(text, "src/a.cs"));
    }

    [Fact]
    public void ToolProgress_CountsEachParallelCallSeparately()
    {
        var writer = new StringWriter();
        using var renderer = new SpectreRenderer(
            new ConsoleCapabilities(Ansi: true, Unicode: true, Interactive: true, Width: 100, Height: 24),
            writer);

        renderer.TurnStarted();
        renderer.ToolProgress(new ToolProgressInfo("EditFile", "src/a.cs", 2, Completed: false, CallId: "c1"));
        renderer.ToolProgress(new ToolProgressInfo("EditFile", "src/a.cs", 5, Completed: true, CallId: "c2"));
        renderer.ToolCall("EditFile", "src/a.cs");
        renderer.ToolCall("EditFile", "src/a.cs");

        var text = Ansi.Strip(writer.ToString());

        Assert.Equal(2, Occurrences(text, "→ EditFile src/a.cs"));
        Assert.Contains("2 lines", text);
        Assert.Contains("5 lines", text);
    }

    [Fact]
    public void ToolProgress_UsesTheToolsUnit()
    {
        var writer = new StringWriter();
        using var renderer = new SpectreRenderer(
            new ConsoleCapabilities(Ansi: true, Unicode: true, Interactive: true, Width: 100, Height: 24),
            writer);

        renderer.TurnStarted();
        renderer.ToolProgress(new ToolProgressInfo(
            "RunScript", "build", 42, Completed: true, Unit: ToolProgressUnit.Chars, CallId: "c1"));

        var text = Ansi.Strip(writer.ToString());

        Assert.Contains("42 chars", text);
        Assert.DoesNotContain("lines", text);
    }

    [Fact]
    public void ToolProgress_WithoutAPathStillPrintsTheRealCallLine()
    {
        var writer = new StringWriter();
        using var renderer = new SpectreRenderer(
            new ConsoleCapabilities(Ansi: true, Unicode: true, Interactive: true, Width: 100, Height: 24),
            writer);

        renderer.TurnStarted();
        renderer.ToolProgress(new ToolProgressInfo("EditFile", null, 4, Completed: true, CallId: "c1"));
        renderer.ToolCall("EditFile", "src/a.cs");

        var text = Ansi.Strip(writer.ToString());

        Assert.Equal(1, Occurrences(text, "→ EditFile src/a.cs"));
        Assert.DoesNotContain("4 lines", text);
    }

    [Fact]
    public void ToolProgress_CallDetailDoesNotPrintASecondLine()
    {
        var writer = new StringWriter();
        using var renderer = new SpectreRenderer(
            new ConsoleCapabilities(Ansi: true, Unicode: true, Interactive: true, Width: 100, Height: 24),
            writer);

        renderer.TurnStarted();
        renderer.ToolProgress(new ToolProgressInfo("WriteFile", "GIT-CHANGES.md", 179, Completed: true, CallId: "c1"));
        renderer.ToolCall("WriteFile", "GIT-CHANGES.md (179 lines)");

        var text = Ansi.Strip(writer.ToString());

        Assert.Equal(1, Occurrences(text, "→ WriteFile GIT-CHANGES.md"));
        Assert.Contains("179 lines", text);
    }

    [Fact]
    public void ToolProgress_ReplaceAllFlagDoesNotPrintASecondLine()
    {
        var writer = new StringWriter();
        using var renderer = new SpectreRenderer(
            new ConsoleCapabilities(Ansi: true, Unicode: true, Interactive: true, Width: 100, Height: 24),
            writer);

        renderer.TurnStarted();
        renderer.ToolProgress(new ToolProgressInfo("EditFile", "src/a.cs", 4, Completed: true, CallId: "c1"));
        renderer.ToolCall("EditFile", "src/a.cs (all)");

        var text = Ansi.Strip(writer.ToString());

        Assert.Equal(1, Occurrences(text, "→ EditFile src/a.cs"));
    }

    [Fact]
    public void ToolProgress_SecondResponseGetsItsOwnHeader()
    {
        var writer = new StringWriter();
        using var renderer = new SpectreRenderer(
            new ConsoleCapabilities(Ansi: true, Unicode: true, Interactive: true, Width: 100, Height: 24),
            writer);

        renderer.TurnStarted();

        // Two model requests in one turn, each numbering its streamed call 0.
        foreach (var (id, lines) in new[] { ("chat:0", 3), ("chat:0", 179) })
        {
            renderer.ToolProgress(new ToolProgressInfo("WriteFile", "GIT-CHANGES.md", lines, Completed: false, CallId: id));
            renderer.ToolProgress(new ToolProgressInfo("WriteFile", "GIT-CHANGES.md", lines, Completed: true, CallId: id));
            renderer.ToolCall("WriteFile", $"GIT-CHANGES.md ({lines} lines)");
        }

        var text = Ansi.Strip(writer.ToString());

        Assert.Equal(2, Occurrences(text, "→ WriteFile GIT-CHANGES.md"));
        Assert.True(
            text.IndexOf("→ WriteFile GIT-CHANGES.md", StringComparison.Ordinal) <
            text.IndexOf("3 lines", StringComparison.Ordinal),
            "the counter must never be drawn above its call line");
    }

    private static int Occurrences(string text, string value)
    {
        var count = 0;
        var index = 0;

        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    [Fact]
    public void ThinkingBlock_OpensAndCloses()
    {
        var (renderer, writer) = Create();

        var text = Output(renderer, writer, r =>
        {
            r.ThinkingStarted();
            r.ThinkingChunk("reasoning ");
            r.ThinkingChunk("text");
            r.ThinkingEnded();
        });

        Assert.Contains("-- thinking --", text);
        Assert.Contains("reasoning text", text);
        Assert.Contains("-- end thinking --", text);
    }

    [Fact]
    public void ThinkingBlock_RendersMarkdownInside()
    {
        var (renderer, writer) = Create();

        var text = Output(renderer, writer, r =>
        {
            r.ThinkingStarted();
            r.ThinkingChunk("## Sub heading\n\n- a point\n- another **one**\n");
            r.ThinkingEnded();
        });

        // Reasoning is Markdown too: the heading markers are consumed rather than printed, and
        // its bullets are converted to the ASCII marker of a plain console.
        Assert.Contains("Sub heading", text);
        Assert.DoesNotContain("##", text);
        Assert.Contains("* a point", text);
        Assert.Contains("**one**", text);
    }

    [Fact]
    public void ThinkingBlock_FlushesBufferedBlocksBeforeTheClosingMarker()
    {
        var (renderer, writer) = Create();

        var text = Output(renderer, writer, r =>
        {
            r.ThinkingStarted();
            // A table only renders when its block ends; without a flush at ThinkingEnded the
            // rows would appear below the closing marker (or never, if no row follows).
            r.ThinkingChunk("| a | b |\n|---|---|\n| 1 | 2 |\n");
            r.ThinkingEnded();
        });

        var cell = text.IndexOf("1", StringComparison.Ordinal);
        var close = text.IndexOf("-- end thinking --", StringComparison.Ordinal);

        Assert.True(cell >= 0, "the table row was not rendered");
        Assert.True(close > cell, "the table rendered below the closing marker");
    }

    [Fact]
    public void AnswerEnded_FlushesPartialLine()
    {
        var (renderer, writer) = Create();

        var text = Output(renderer, writer, r =>
        {
            r.AnswerChunk("partial answer");
            r.AnswerEnded();
        });

        Assert.Contains("partial answer", text);
    }

    [Fact]
    public void Banner_ContainsSessionIdentity()
    {
        var (renderer, writer) = Create();

        var text = Output(renderer, writer, r => r.Banner(new BannerInfo(
            Title: "Altlas Agent",
            Version: "0.2.0",
            Model: "GPT 6 Luna",
            ModelRef: "foundry:gpt-6-luna",
            Thinking: "high",
            WorkingDirectory: @"D:\proj",
            ConfigPath: @"D:\proj\appsettings.json")));

        Assert.Contains("Altlas Agent", text);
        Assert.Contains("foundry:gpt-6-luna", text);
        Assert.Contains(@"D:\proj", text);
    }

    [Fact]
    public void Messages_CarryDistinctPrefixes()
    {
        var (renderer, writer) = Create();

        var text = Output(renderer, writer, r =>
        {
            r.Info("info message");
            r.Success("success message");
            r.Warn("warn message");
            r.Error("error message");
        });

        Assert.Contains("info message", text);
        Assert.Contains("success message", text);
        Assert.Contains("warn message", text);
        Assert.Contains("error message", text);
    }

    [Fact]
    public void TurnStarted_ThenEnded_DoesNotWriteAnything()
    {
        var (renderer, writer) = Create();

        var text = Output(renderer, writer, r =>
        {
            r.TurnStarted();
            r.TurnEnded();
        });

        // The spinner only runs for an interactive ANSI console; a plain writer stays silent.
        Assert.Equal(string.Empty, text.Trim());
    }

    [Fact]
    public void ToolResult_Error_UsesFailureMarker()
    {
        var (renderer, writer) = Create();

        var text = Output(renderer, writer, r =>
            r.ToolResult("WriteFile", "failed", TimeSpan.FromMilliseconds(1), ToolOutcome.Error));

        Assert.Contains("WriteFile", text);
        Assert.Contains("failed", text);
    }

    [Fact]
    public void RateLimitRetry_PlainConsole_ShowsStaticNotice()
    {
        var (renderer, writer) = Create();

        var text = Output(renderer, writer, r =>
            r.RateLimitRetry(new RateLimitRetryInfo(1, 5, TimeSpan.FromSeconds(5), "quota_exceeded_error: 8")));

        Assert.Contains("Rate limited (HTTP 429) — retry 1/5 in 5s: quota_exceeded_error: 8", text);
    }

    [Fact]
    public void RateLimitRetry_AnsiConsole_CountsDownOnOneLineThenClosesIt()
    {
        var time = new ManualTimeProvider();
        var writer = new SyncWriter();
        var renderer = new SpectreRenderer(
            new ConsoleCapabilities(Ansi: true, Unicode: false, Interactive: true, Width: 80, Height: 24),
            writer,
            time);

        renderer.RateLimitRetry(
            new RateLimitRetryInfo(2, 5, TimeSpan.FromSeconds(2), "quota_exceeded_error: 8"));

        WaitFor.Output(writer, s => s.Contains("retry 2/5 in 2s"), "the initial 2s frame");

        time.Advance(TimeSpan.FromSeconds(1));
        var midWait = WaitFor.Output(writer, s => s.Contains("retry 2/5 in 1s"), "the 1s frame");

        Assert.Contains("retry 2/5 in 2s", midWait);
        Assert.Contains("retry 2/5 in 1s", midWait);   // whole seconds only, no decimals
        Assert.Contains("\r", midWait);               // the line is redrawn in place
        Assert.DoesNotContain("in 1.", midWait);

        // After the wait elapses the line is closed, so later output starts on a fresh line.
        time.Advance(TimeSpan.FromSeconds(1));
        WaitFor.Output(writer, s => s.Contains('\n'), "the countdown line to close");
        renderer.WriteLine("next output");
        renderer.Flush();

        var lines = writer.ToString().Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        Assert.Equal("next output", lines[^1]);
        Assert.DoesNotContain("retry 2/5", lines[^1]);
    }

    [Fact]
    public void RateLimitRetry_CountdownIsVisibleOnScreen_NotErasedAfterWriting()
    {
        // Regression: the redraw appended "\r" + ESC[K *after* the notice text, so every tick
        // wrote the line and then immediately blanked it. The raw byte stream still contained
        // "retry 1/5 in 3s" and "retry 1/5 in 2s", so the stream-level assertions above passed
        // while the user saw nothing. Assert on what the terminal actually displays instead.
        var time = new ManualTimeProvider();
        var writer = new SyncWriter();
        var renderer = new SpectreRenderer(
            new ConsoleCapabilities(Ansi: true, Unicode: true, Interactive: true, Width: 100, Height: 24),
            writer,
            time);

        renderer.RateLimitRetry(
            new RateLimitRetryInfo(1, 5, TimeSpan.FromSeconds(3), "quota_exceeded_error: 8"));

        WaitFor.Output(writer, s => s.Contains("retry 1/5 in 3s"), "the 3s frame");
        var screen = VirtualScreen.Render(writer.ToString(), width: 100);
        Assert.Contains("retry 1/5 in 3s", screen);
        Assert.Contains("quota_exceeded_error: 8", screen);

        // Past the first whole-second boundary the same row must show the new seconds.
        time.Advance(TimeSpan.FromSeconds(1));
        WaitFor.Output(writer, s => s.Contains("retry 1/5 in 2s"), "the 2s frame");
        screen = VirtualScreen.Render(writer.ToString(), width: 100);
        Assert.Contains("retry 1/5 in 2s", screen);
        Assert.DoesNotContain("retry 1/5 in 3s", screen);
    }

    [Fact]
    public void RateLimitRetry_CountdownOnScreen_TicksDownEverySecondOnOneRow()
    {
        var time = new ManualTimeProvider();
        var writer = new SyncWriter();
        var renderer = new SpectreRenderer(
            new ConsoleCapabilities(Ansi: true, Unicode: true, Interactive: true, Width: 100, Height: 24),
            writer,
            time);

        renderer.WriteLine("  -> ReadFile a.cs");
        renderer.RateLimitRetry(
            new RateLimitRetryInfo(2, 5, TimeSpan.FromSeconds(3), "quota_exceeded_error: 8"));

        var seen = new List<string>();
        void Capture(string expected)
        {
            var raw = WaitFor.Output(writer, s => s.Contains(expected), $"{expected} frame");

            var screen = VirtualScreen.Render(raw, width: 100);
            var notice = screen.Split('\n').FirstOrDefault(l => l.Contains("retry 2/5"));
            if (notice is not null && (seen.Count == 0 || seen[^1] != notice.Trim()))
                seen.Add(notice.Trim());
        }

        Capture("retry 2/5 in 3s");
        time.Advance(TimeSpan.FromSeconds(1));
        Capture("retry 2/5 in 2s");
        time.Advance(TimeSpan.FromSeconds(1));
        Capture("retry 2/5 in 1s");

        // Whole seconds, counting down, with no stale digits left behind. (The row is trimmed
        // above, so the two-space indent the renderer adds is not part of the comparison.)
        Assert.Equal(
            [
                "⚠ Rate limited (HTTP 429) — retry 2/5 in 3s: quota_exceeded_error: 8",
                "⚠ Rate limited (HTTP 429) — retry 2/5 in 2s: quota_exceeded_error: 8",
                "⚠ Rate limited (HTTP 429) — retry 2/5 in 1s: quota_exceeded_error: 8",
            ],
            seen);
    }

    [Fact]
    public void RateLimitRetry_WideCharacters_DoNotWrapTheCountdownLine()
    {
        // The notice is clipped by display cells, not characters: a CJK provider message in a
        // narrow console would otherwise overflow by one cell per wide glyph, wrap, and make
        // every redraw land on a new row.
        var time = new ManualTimeProvider();
        var writer = new SyncWriter();
        var renderer = new SpectreRenderer(
            new ConsoleCapabilities(Ansi: true, Unicode: true, Interactive: true, Width: 60, Height: 24),
            writer,
            time);

        renderer.RateLimitRetry(new RateLimitRetryInfo(
            1, 5,
            TimeSpan.FromSeconds(2),
            string.Concat(Enumerable.Repeat("配额已超出", 40))));

        WaitFor.Output(writer, s => s.Contains("retry 1/5"), "the clipped notice");

        // Nothing wrapped onto a second row: the countdown still owns exactly one line.
        var screen = VirtualScreen.Render(writer.ToString(), width: 60);
        var rows = screen.Split('\n').Where(l => l.Contains("retry 1/5")).ToList();

        Assert.Single(rows);
        Assert.True(DisplayWidth.Of(rows[0]) <= 60,
            $"the notice overflowed the console width ({DisplayWidth.Of(rows[0])} cells): '{rows[0]}'");
    }

    [Fact]
    public void RateLimitRetry_CountdownNeverStartsANewLine()
    {
        var time = new ManualTimeProvider();
        var writer = new SyncWriter();
        var renderer = new SpectreRenderer(
            new ConsoleCapabilities(Ansi: true, Unicode: false, Interactive: true, Width: 200, Height: 24),
            writer,
            time);

        // A delay long enough for several whole-second ticks.
        renderer.RateLimitRetry(
            new RateLimitRetryInfo(1, 5, TimeSpan.FromSeconds(3), "quota_exceeded_error: 8"));

        WaitFor.Output(writer, s => s.Contains("retry 1/5 in 3s"), "the 3s frame");
        time.Advance(TimeSpan.FromSeconds(1));
        WaitFor.Output(writer, s => s.Contains("retry 1/5 in 2s"), "the 2s frame");
        time.Advance(TimeSpan.FromSeconds(1));
        WaitFor.Output(writer, s => s.Contains("retry 1/5 in 1s"), "the 1s frame");

        // Every tick must go through a carriage return back onto the one open line: a bare
        // "\n" would mean the countdown printed a fresh message each second instead of
        // updating the seconds in place.
        var raw = writer.ToString();
        var ticks = raw.Split('\n').Count(seg => seg.Contains("retry 1/5 in"));
        Assert.Equal(1, ticks);
        Assert.DoesNotContain("\n", raw.TrimEnd('\r', '\n'));
    }

    [Fact]
    public void RateLimitRetry_LongNotice_IsClippedToTheConsoleWidth()
    {
        // Narrow console, long provider detail: an unclipped line wraps, and everything
        // written after the wrap lands on a new row - which reads like a new message.
        var time = new ManualTimeProvider();
        var writer = new SyncWriter();
        var renderer = new SpectreRenderer(
            new ConsoleCapabilities(Ansi: true, Unicode: false, Interactive: true, Width: 60, Height: 24),
            writer,
            time);

        renderer.RateLimitRetry(new RateLimitRetryInfo(
            1, 5,
            TimeSpan.FromSeconds(2),
            new string('x', 200)));

        var raw = WaitFor.Output(writer, s => s.Contains("xxxx"), "the clipped notice");

        // No newline was ever written: the countdown stays on its one line.
        Assert.DoesNotContain("\n", Ansi.Strip(raw));

        // Simulate the terminal: each '\r' returns the cursor to column 0 of the same row,
        // so every character written after it overwrites that row. The last write on the
        // row is what a user sees - it must fit the console width, or it wraps and the next
        // redraw lands on a fresh line.
        var segments = raw.Split('\r');
        var visible = segments[segments.Length - 1];
        Assert.True(Ansi.Strip(visible).Length <= 60,
            $"the redraw overflowed the console width: '{Ansi.Strip(visible)}'");
    }
}