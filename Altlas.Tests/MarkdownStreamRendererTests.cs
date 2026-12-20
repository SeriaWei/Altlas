using Altlas.Ui;
using Xunit;

namespace Altlas.Tests;

public class MarkdownStreamRendererTests
{
    private const int Width = 78;

    [Fact]
    public void LivePreview_ShowsUnterminatedLineImmediately()
    {
        var capabilities = new ConsoleCapabilities(true, Unicode: true, Interactive: false, Width, 24);
        var writer = new StringWriter();
        var renderer = new MarkdownStreamRenderer(
            writer, new Theme(capabilities), ansi: true, width: Width, dim: true, live: true);

        renderer.Write("partial thought");

        Assert.Contains("partial thought", writer.ToString());

        renderer.Write(" continues\n");
        renderer.Flush();

        var text = Ansi.Strip(writer.ToString());
        Assert.Contains("partial thought continues", text);
    }

    [Fact]
    public void NonLiveRenderer_HoldsUnterminatedLineUntilFlush()
    {
        var capabilities = new ConsoleCapabilities(true, Unicode: true, Interactive: false, Width, 24);
        var writer = new StringWriter();
        var renderer = new MarkdownStreamRenderer(
            writer, new Theme(capabilities), ansi: true, width: Width, dim: true);

        renderer.Write("partial thought");

        Assert.DoesNotContain("partial thought", writer.ToString());

        renderer.Flush();
        Assert.Contains("partial thought", writer.ToString());
    }

    private static string Render(string chunk, bool ansi = false, int width = Width, bool unicode = false)
    {
        var capacities = new ConsoleCapabilities(ansi, unicode, Interactive: false, width, 24);
        var writer = new StringWriter();
        var renderer = new MarkdownStreamRenderer(writer, new Theme(capacities), ansi, width);
        renderer.Write(chunk);
        renderer.Flush();
        return Ansi.Strip(writer.ToString());
    }

    private static string RenderUnicode(string chunk, bool ansi = false, int width = Width) =>
        Render(chunk, ansi, width, unicode: true);

    private static List<string> Lines(string text) =>
        text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();

    /// <summary>Renders without stripping the escape sequences, so styling can be asserted.</summary>
    private static string RenderRaw(string chunk, bool dim = false, int width = Width)
    {
        var capacities = new ConsoleCapabilities(true, Unicode: true, Interactive: false, width, 24);
        var writer = new StringWriter { NewLine = "\n" };
        var renderer = new MarkdownStreamRenderer(writer, new Theme(capacities), ansi: true, width, dim);
        renderer.Write(chunk);
        renderer.Flush();
        return writer.ToString();
    }

    private static bool IsFrameGlyph(char c) => "┌┐└┘│─┼".Contains(c);

    /// <summary>
    /// The SGR state every frame glyph in the stream is drawn in, by replaying the escape
    /// sequences the way a terminal would.
    /// </summary>
    private static List<string> FrameColors(string raw)
    {
        var colors = new List<string>();

        foreach (var line in raw.Split('\n'))
        {
            var active = "(default)";

            for (var i = 0; i < line.Length; i++)
            {
                if (line[i] == '\u001b')
                {
                    var end = line.IndexOf('m', i);
                    active = line[(i + 2)..end] == "0" ? "(default)" : line[(i + 2)..end];
                    i = end;
                    continue;
                }

                if (IsFrameGlyph(line[i]))
                    colors.Add(active);
            }
        }

        return colors;
    }

    // ------------------------------------------------------------------ streaming

    [Fact]
    public void StreamsAcrossChunks()
    {
        var writer = new StringWriter();
        var renderer = new MarkdownStreamRenderer(writer, new Theme(ConsoleCapabilities.Plain), false);

        renderer.Write("hello ");
        Assert.Equal(string.Empty, writer.ToString());

        renderer.Write("first line\n");
        renderer.Write("second ");
        renderer.Write("line\n");
        renderer.Flush();

        var output = writer.ToString();
        Assert.Contains("first line", output);
        Assert.Contains("second line", output);
    }

    [Fact]
    public void ChunkBoundaries_DoNotChangeTheResult()
    {
        // The whole document rendered at once and the same document fed in one-character
        // chunks must be identical: streaming is a delivery detail, not a different layout.
        const string Markdown =
            "# Title\n\nSome **bold** text.\n\n- a\n- b\n\n```csharp\nvar x = 1;\n```\n\n| a | b |\n|---|---|\n| 1 | 2 |\n";

        var whole = Render(Markdown);

        var writer = new StringWriter();
        var renderer = new MarkdownStreamRenderer(writer, new Theme(ConsoleCapabilities.Plain), false, Width);
        foreach (var c in Markdown)
            renderer.Write(c.ToString());

        renderer.Flush();

        Assert.Equal(whole, writer.ToString());
    }

    [Fact]
    public void CrLfSplitAcrossChunks_LeavesNoStrayCarriageReturn()
    {
        // The \r\n of a CRLF stream may arrive as two chunks. Nothing may leave the \r behind
        // in the middle of the output, where it would move the cursor back over the text.
        var writer = new StringWriter { NewLine = "\n" };
        var renderer = new MarkdownStreamRenderer(writer, new Theme(ConsoleCapabilities.Plain), false, Width);

        renderer.Write("line one\r");
        renderer.Write("\nline two\r\n");
        renderer.Flush();

        Assert.DoesNotContain("\r", writer.ToString());
        Assert.Contains("line one", writer.ToString());
        Assert.Contains("line two", writer.ToString());
    }

    // ------------------------------------------------------------------- inline

    [Fact]
    public void InlineMarkup_IsStyledButTextIsKept()
    {
        // Without ANSI the source markup is kept verbatim, which is what a redirected log
        // should show; the styling is what disappears.
        var text = Render("This is **bold**, *italic* and `code`.\n");

        Assert.Contains("**bold**", text);
        Assert.Contains("*italic*", text);
        Assert.Contains("`code`", text);
    }

    [Fact]
    public void InlineMarkup_IsNotRenderedAsAsterisksWhenAnsiIsOn()
    {
        var text = Render("This is **bold**, *italic* and `code`.\n", ansi: true);

        // The markers are consumed by the parser, so only the words remain visible.
        Assert.Contains("bold", text);
        Assert.DoesNotContain("**", text);
        Assert.DoesNotContain("*italic*", text);
    }

    [Fact]
    public void AnsiOn_EmitsEscapeSequences()
    {
        var writer = new StringWriter();
        var renderer = new MarkdownStreamRenderer(
            writer, new Theme(ConsoleCapabilities.Plain), true, Width);

        renderer.Write("**bold**\n");
        renderer.Flush();

        Assert.Contains("\x1b[", writer.ToString());
    }

    [Fact]
    public void AnsiOff_EmitsNoEscapeSequences()
    {
        var writer = new StringWriter();
        var renderer = new MarkdownStreamRenderer(
            writer, new Theme(ConsoleCapabilities.Plain), false, Width);

        renderer.Write("**bold** `code` # Heading\n- item\n```csharp\nvar x = 1;\n```\n| a | b |\n|---|---|\n| 1 | 2 |\n");
        renderer.Flush();

        Assert.False(writer.ToString().Contains('\u001b'));
    }

    [Fact]
    public void Link_ShowsTextAndUrl()
    {
        var text = Render("see [the docs](https://example.com/a) now\n", ansi: true);

        Assert.Contains("the docs", text);
        Assert.Contains("https://example.com/a", text);
    }

    [Fact]
    public void BoldItalic_CombinesBothStyles()
    {
        var text = Render("***both***\n", ansi: true);

        Assert.Contains("both", text);
        Assert.DoesNotContain("*", text);
    }

    // ----------------------------------------------------------------- headings

    [Fact]
    public void Heading_IsNotPrefixedWithHashes()
    {
        var text = Render("## Section title\n");

        Assert.Contains("Section title", text);
        Assert.DoesNotContain("##", text);
    }

    [Fact]
    public void Heading_UnicodeMarkerSeparatesTitleFromGlyph()
    {
        var lines = Lines(RenderUnicode("## Section title\n"));

        Assert.Contains("■ Section title", lines);
    }

    [Fact]
    public void Heading_ClosingHashesAreDropped()
    {
        Assert.Equal("Title", Lines(Render("# Title ###\n"))[0].Trim());
    }

    [Fact]
    public void Heading_KeepsItsTitleUnderAnsi()
    {
        // Regression: the regex once captured the level and dropped the body, so a heading
        // rendered as a bare bullet with no text.
        Assert.Contains("Section title", Render("## Section title\n", ansi: true));
    }

    // -------------------------------------------------------------------- lists

    [Fact]
    public void Bullet_IsConverted()
    {
        var text = Render("- first\n- second\n");

        Assert.Contains("first", text);
        Assert.Contains("second", text);
        Assert.DoesNotContain("- first", text);
    }

    [Fact]
    public void NestedLists_UseDistinctMarkers()
    {
        var lines = Lines(RenderUnicode("- one\n  - two\n    - three\n"));

        Assert.StartsWith("• one", lines[0]);
        Assert.StartsWith("  ◦ two", lines[1]);
        Assert.StartsWith("    ▪ three", lines[2]);
    }

    [Fact]
    public void OrderedList_KeepsItsNumbers()
    {
        var lines = Lines(Render("1. first\n2. second\n"));

        Assert.StartsWith("1. first", lines[0]);
        Assert.StartsWith("2. second", lines[1]);
    }

    [Fact]
    public void TaskList_DistinguishesDoneFromOpen()
    {
        var lines = Lines(RenderUnicode("- [ ] todo\n- [x] done\n"));

        Assert.StartsWith("☐ todo", lines[0]);
        Assert.StartsWith("☑ done", lines[1]);
    }

    [Fact]
    public void ListIndent_IsNotColoured()
    {
        // The two-space indent of a nested item must not be wrapped in an SGR sequence:
        // colouring the whitespace paints a block of empty cells.
        var writer = new StringWriter();
        var renderer = new MarkdownStreamRenderer(
            writer, new Theme(ConsoleCapabilities.Plain), true, Width);

        renderer.Write("- parent\n  - child\n");
        renderer.Flush();

        var childLine = Lines(writer.ToString())[1];

        Assert.StartsWith("  \x1b[", childLine);
    }

    // -------------------------------------------------------------------- quote

    [Fact]
    public void Quote_KeepsItsText()
    {
        // Regression: the regex exposed one group while the code read the second, so every
        // quoted line rendered as a bare marker with the text thrown away.
        var text = Render("> quoted line\n");

        Assert.Contains("quoted line", text);
    }

    [Fact]
    public void Quote_RepeatsMarkerOnWrappedContinuation()
    {
        var quote = "> " + string.Join(' ', Enumerable.Repeat("wrapped", 30)) + "\n";
        var lines = Lines(RenderUnicode(quote, width: 40)).Where(l => l.Length > 0).ToList();

        Assert.True(lines.Count > 1, "the quote should have wrapped");
        Assert.All(lines, l => Assert.StartsWith("│ ", l));
    }

    // -------------------------------------------------------------- code blocks

    [Fact]
    public void FencedCodeBlock_RendersLabelAndContent()
    {
        var text = RenderUnicode("```csharp\nvar x = 1;\n```\n");

        Assert.Contains("csharp", text);
        Assert.Contains("var x = 1;", text);
    }

    [Fact]
    public void FencedCodeBlock_IsDrawnAsABoxWithLineNumbers()
    {
        var lines = Lines(RenderUnicode("```csharp\nvar x = 1;\nvar y = 2;\n```\n"))
            .Where(l => l.Length > 0).ToList();

        Assert.StartsWith("┌─ csharp ", lines[0]);
        Assert.EndsWith("┐", lines[0]);
        Assert.Contains("  1  var x = 1;", lines[1]);
        Assert.Contains("  2  var y = 2;", lines[2]);
        Assert.StartsWith("└", lines[^1]);
    }

    [Fact]
    public void FencedCodeBlock_EveryLineIsTheSameWidth()
    {
        var lines = Lines(RenderUnicode("```csharp\nvar x = 1;\nvar y = 2;\n```\n"))
            .Where(l => l.Length > 0).ToList();

        var widths = lines.Select(DisplayWidth.Of).Distinct().ToList();

        Assert.Single(widths);
    }

    [Fact]
    public void MarkdownInsideCodeBlock_IsNotStyled()
    {
        var text = RenderUnicode("```\n- not a bullet\n**not bold**\n```\n");

        Assert.Contains("- not a bullet", text);
        Assert.Contains("**not bold**", text);
    }

    [Fact]
    public void UnknownLanguage_StillRendersTheCode()
    {
        var text = RenderUnicode("```go\nfunc main() {}\n```\n", ansi: true);

        Assert.Contains("func main() {}", text);
        Assert.Contains("go", text);
    }

    [Fact]
    public void KnownLanguage_IsColoured()
    {
        var writer = new StringWriter();
        var renderer = new MarkdownStreamRenderer(
            writer, new Theme(ConsoleCapabilities.Plain), true, Width);

        renderer.Write("```csharp\nvar x = 1;\n```\n");
        renderer.Flush();

        var raw = writer.ToString();

        // The keyword and the number are each wrapped in their own SGR sequence.
        Assert.Contains("\x1b[1;34mvar\x1b[0m", raw);
        Assert.Contains("\x1b[35m1\x1b[0m", raw);
    }

    [Fact]
    public void LongCodeLine_WrapsInsideTheBox()
    {
        var lines = Lines(RenderUnicode($"```\n{new string('x', 200)}\n```\n"))
            .Where(l => l.Length > 0).ToList();

        Assert.True(lines.Count > 3, "a 200-character line should wrap into several rows");
        Assert.All(lines, l => Assert.True(DisplayWidth.Of(l) <= Width,
            $"line overflows the console: {DisplayWidth.Of(l)} cells"));
    }

    [Fact]
    public void UnterminatedFence_IsClosedOnFlush()
    {
        var text = RenderUnicode("```\nleft open\n");

        Assert.Contains("left open", text);
        Assert.Contains("└", text);
    }

    [Fact]
    public void CodeBlock_WithoutAKnownWidthFallsBackToPlainText()
    {
        // No console width means the box cannot be laid out, and a long line would stick out
        // past a right border drawn at an assumed width. The code must still be shown.
        var lines = Lines(Render("```csharp\nvar x = 1;\n```\n", width: 0))
            .Where(l => l.Trim().Length > 0).ToList();

        Assert.Contains("var x = 1;", lines);
        Assert.DoesNotContain("│", lines[0]);
        Assert.DoesNotContain("└", string.Join('\n', lines));
    }

    [Fact]
    public void CodeBlock_LineNumbersOverThreeDigits_KeepTheBordersAligned()
    {
        // 1000+ lines push the gutter past its budget; the text column gives up the extra
        // cells so the right border stays in one column.
        var code = string.Concat(Enumerable.Repeat("x\n", 1001));
        var lines = Lines(RenderUnicode($"```\n{code}```\n", width: 60))
            .Where(l => l.StartsWith('│')).ToList();

        var widths = lines.Select(DisplayWidth.Of).Distinct().ToList();

        Assert.Single(widths);
        Assert.Contains("1001", lines[^1]);
    }

    [Fact]
    public void TildeFence_IsHandledLikeBackticks()
    {
        var text = RenderUnicode("~~~python\nprint(1)\n~~~\n");

        Assert.Contains("python", text);
        Assert.Contains("print(1)", text);
        Assert.Contains("└", text);
    }

    [Fact]
    public void BlankLineInsideCodeBlock_IsKeptAsAnEmptyRow()
    {
        var lines = Lines(RenderUnicode("```\na\n\nb\n```"))
            .Where(l => l.StartsWith('│') && !l.StartsWith("│─")).ToList();

        // Three content rows, each still a full-width box row.
        Assert.Equal(3, lines.Count);
        Assert.All(lines, l => Assert.Equal(DisplayWidth.Of(lines[0]), DisplayWidth.Of(l)));
    }

    [Fact]
    public void CodeBlock_KeepsMarkdownInsideFencesVerbatim()
    {
        // A heading or list inside a fence is code, not markup.
        var text = RenderUnicode("```\n# not a heading\n- not a bullet\n```");

        Assert.Contains("# not a heading", text);
        Assert.Contains("- not a bullet", text);
    }

    // ------------------------------------------------------------------- tables

    [Fact]
    public void Table_RendersAllRows()
    {
        var text = Render("| name | value |\n|---|---|\n| alpha | 1 |\n| beta | 2 |\n");

        Assert.Contains("alpha", text);
        Assert.Contains("beta", text);
        Assert.Contains("1", text);
        Assert.DoesNotContain("|---|", text);
    }

    [Fact]
    public void Table_HeaderIsSeparatedAndKept()
    {
        var lines = Lines(RenderUnicode("| name | value |\n|---|---|\n| alpha | 1 |\n"))
            .Where(l => l.Length > 0).ToList();

        Assert.Contains("name", lines[0]);
        Assert.StartsWith("│────", lines[1]);
        Assert.Contains("alpha", lines[2]);
    }

    [Fact]
    public void Table_ColumnsAreAlignedByDisplayWidth()
    {
        // CJK glyphs are two cells wide, so a table measured in characters misaligns: the
        // border would sit at a different column on a row that contains Chinese text.
        var rows = Lines(RenderUnicode("| 名称 | value |\n|---|---|\n| 中文 | 1 |\n| ok | 22 |\n"))
            .Where(l => l.Length > 0 && l.StartsWith('│') && !l.StartsWith("│─"))
            .ToList();

        Assert.Equal(3, rows.Count);

        // Every row puts its column border in the same cell of the line.
        foreach (var row in rows)
        {
            Assert.Equal(DisplayWidth.Of(rows[0]), DisplayWidth.Of(row));
        }
    }

    [Fact]
    public void Table_RespectsColumnAlignment()
    {
        var lines = Lines(RenderUnicode("| left | center | right |\n|:--|:-:|--:|\n| a | b | c |\n"))
            .Where(l => l.Length > 0).ToList();

        var body = lines[^1];

        // "a" is left aligned, "b" centred, "c" right aligned inside their columns.
        Assert.Contains("| left |", lines[0].Replace("│", "|"));
        Assert.Matches(@"\|\s+a\s+\|\s+b\s+\|\s+c\s+\|", body.Replace("│", "|"));
    }

    [Fact]
    public void Table_InlineMarkupInCellsIsStyled()
    {
        var text = RenderUnicode("| key | desc |\n|---|---|\n| **bold** | `code` |\n", ansi: true);

        Assert.Contains("bold", text);
        Assert.Contains("`code`", text);
    }

    [Fact]
    public void WideTable_FitsTheConsole()
    {
        var row = $"| {new string('w', 40)} | {new string('v', 40)} | end |";
        var lines = Lines(RenderUnicode($"| a | b | c |\n|---|---|---|\n{row}\n"))
            .Where(l => l.Length > 0).ToList();

        Assert.All(lines, l => Assert.True(DisplayWidth.Of(l) <= Width,
            $"table row overflows the console: {DisplayWidth.Of(l)} cells"));
    }

    [Fact]
    public void OverlongCell_IsClippedWithAnEllipsis()
    {
        var text = RenderUnicode($"| a | b |\n|---|---|\n| {new string('w', 200)} | end |\n", width: 40);

        Assert.Contains("…", text);
    }

    [Fact]
    public void Table_IsFlushedAtEndOfStream()
    {
        // No trailing newline: the last row must still be drawn rather than staying buffered.
        var text = RenderUnicode("| a | b |\n|---|---|\n| 1 | 2 |");

        Assert.Contains("1", text);
        Assert.Contains("2", text);
    }

    // ------------------------------------------------------------------ wrapping

    [Fact]
    public void LongParagraph_WrapsToTheConsoleWidth()
    {
        var lines = Lines(Render("word " + string.Join(' ', Enumerable.Repeat("alpha", 60)) + "\n"))
            .Where(l => l.Length > 0).ToList();

        Assert.True(lines.Count > 1, "the paragraph should have wrapped");
        Assert.All(lines, l => Assert.True(DisplayWidth.Of(l) <= Width,
            $"line overflows the console: {DisplayWidth.Of(l)} cells"));
    }

    [Fact]
    public void CjkParagraph_WrapsByDisplayWidth()
    {
        var text = string.Concat(Enumerable.Repeat("这是一段很长的中文段落，用来测试按显示宽度折行的效果。", 4));
        var lines = Lines(RenderUnicode(text + "\n")).Where(l => l.Length > 0).ToList();

        Assert.True(lines.Count > 1, "the paragraph should have wrapped");
        Assert.All(lines, l => Assert.True(DisplayWidth.Of(l) <= Width,
            $"line overflows the console: {DisplayWidth.Of(l)} cells"));
    }

    [Fact]
    public void LongWord_IsSplitRatherThanOverflowing()
    {
        var lines = Lines(Render(new string('a', 200) + "\n")).Where(l => l.Length > 0).ToList();

        Assert.True(lines.Count > 1, "a long word should be split");
        Assert.All(lines, l => Assert.True(DisplayWidth.Of(l) <= Width,
            $"line overflows the console: {DisplayWidth.Of(l)} cells"));
    }

    [Fact]
    public void WrappedListItem_HangsUnderItsText()
    {
        var item = "- " + string.Join(' ', Enumerable.Repeat("word", 40)) + "\n";
        var lines = Lines(RenderUnicode(item, width: 40)).Where(l => l.Length > 0).ToList();

        Assert.True(lines.Count > 1, "the item should have wrapped");
        Assert.All(lines.Skip(1), l => Assert.StartsWith("  ", l));
    }

    // ------------------------------------------------------------------ frames

    [Fact]
    public void CodeBlockFrames_UseTheDefaultForeground()
    {
        // A box whose top and bottom are grey while its sides are the default colour reads as
        // a broken frame, so no frame glyph may carry a colour in a normal stream.
        var raw = RenderRaw("```csharp\nvar x = 1;\n```\n");

        Assert.NotEmpty(FrameColors(raw));
        Assert.All(FrameColors(raw), color => Assert.Equal("(default)", color));
    }

    [Fact]
    public void TableFrames_UseTheDefaultForeground()
    {
        var raw = RenderRaw("| a | b |\n|---|---|\n| 1 | 2 |\n");

        Assert.NotEmpty(FrameColors(raw));
        Assert.All(FrameColors(raw), color => Assert.Equal("(default)", color));
    }

    [Fact]
    public void LanguageLabel_SharesTheFrameColour()
    {
        // The label sits inside the top border; a colour of its own would split that one line
        // into two tints.
        var top = RenderRaw("```csharp\nx\n```").Split('\n')[0];

        // Ordinal: a culture-sensitive comparison treats a control character as having no
        // collation weight and reports it as present at position 0 of every string.
        Assert.DoesNotContain("\u001b", top, StringComparison.Ordinal);
    }

    [Fact]
    public void DimmedStream_FramesAreAllDimmed()
    {
        // In the reasoning block everything - frames included - is muted as one; the frames
        // must not disagree with each other there either.
        var raw = RenderRaw("## T\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\n```csharp\nvar x = 1;\n```\n", dim: true);

        Assert.NotEmpty(FrameColors(raw));
        Assert.Single(FrameColors(raw).Distinct());
    }

    [Fact]
    public void PlainStream_EmitsNoEscapeSequencesAtAll()
    {
        var writer = new StringWriter { NewLine = "\n" };
        var caps = new ConsoleCapabilities(false, Unicode: true, Interactive: false, Width, 24);
        var renderer = new MarkdownStreamRenderer(writer, new Theme(caps), ansi: false, Width);

        renderer.Write("| a | b |\n|---|---|\n| 1 | 2 |\n\n```\ncode\n```\n");
        renderer.Flush();

        // Ordinal, for the reason given in LanguageLabel_SharesTheFrameColour.
        Assert.DoesNotContain("\u001b", writer.ToString(), StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------- misc

    [Fact]
    public void BlankLines_CollapseToSingleBreak()
    {
        var text = Render("a\n\n\n\nb\n");
        var lines = text.Split('\n').ToList();
        var consecutiveBlanks = 0;
        var maxConsecutive = 0;

        foreach (var line in lines)
        {
            if (line.Trim().Length == 0)
                consecutiveBlanks++;
            else
                maxConsecutive = Math.Max(maxConsecutive, consecutiveBlanks);
        }

        Assert.True(maxConsecutive <= 1, $"expected at most one blank line, saw {maxConsecutive}");
    }

    [Fact]
    public void HorizontalRule_IsDrawn()
    {
        var text = RenderUnicode("before\n\n---\n\nafter\n");

        Assert.Contains("────", text);
        Assert.Contains("before", text);
        Assert.Contains("after", text);
    }

    [Fact]
    public void PlainOutput_PreservesOriginalMarkup()
    {
        // A redirected log should still show what the model wrote; only the styling is lost.
        var text = Render("# Title\n\n- item with **bold**\n");

        Assert.Contains("Title", text);
        Assert.Contains("**bold**", text);
    }

    [Fact]
    public void WidthZero_DisablesWrapping()
    {
        var long_ = new string('a', 200) + "\n";
        var lines = Lines(Render(long_, width: 0)).Where(l => l.Length > 0 && l.StartsWith('a')).ToList();

        Assert.Single(lines);
        Assert.Equal(200, lines[0].Length);
    }
}
