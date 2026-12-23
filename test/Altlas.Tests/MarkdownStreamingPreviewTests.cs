using Altlas.Ui;
using Xunit;

namespace Altlas.Tests;

public class MarkdownStreamingPreviewTests
{
    private static (MarkdownStreamRenderer Renderer, StringWriter Writer) Live(
        int width = 60, int height = 24, bool dim = false)
    {
        var caps = new ConsoleCapabilities(true, Unicode: true, Interactive: false, width, height);
        var writer = new StringWriter { NewLine = "\n" };
        var renderer = new MarkdownStreamRenderer(
            writer, new Theme(caps), ansi: true, width, dim: dim, live: true, height: height);
        return (renderer, writer);
    }

    private static List<string> VisibleLines(StringWriter writer, int width) =>
        VirtualScreen.Render(writer.ToString(), width)
            .Split('\n')
            .Select(l => l.TrimEnd())
            .Where(l => l.Length > 0)
            .ToList();

    [Fact]
    public void IncrementalRedraw_KeepsEarlierRowsAndReplacesTheTail()
    {
        var (renderer, writer) = Live();

        renderer.Write("first");
        renderer.Write(" line\n");
        renderer.Write("second");
        renderer.Write(" line");
        renderer.Flush();

        var lines = VisibleLines(writer, 60);
        Assert.Equal(2, lines.Count);
        Assert.Equal("first line", lines[0].Trim());
        Assert.Equal("second line", lines[1].Trim());
    }

    [Fact]
    public void RapidTokenUpdates_DoNotDuplicateOrLoseText()
    {
        var (renderer, writer) = Live();

        renderer.Write(new string('x', 20));
        renderer.Write(" tail");
        renderer.Write("\n");
        renderer.Flush();

        var lines = VisibleLines(writer, 60);
        Assert.Single(lines);
        Assert.Equal(new string('x', 20) + " tail", lines[0].Trim());
    }

    [Fact]
    public void AnswerPreview_ShowsUnterminatedLineImmediately()
    {
        var (renderer, writer) = Live();

        renderer.Write("streaming answer");

        var lines = VisibleLines(writer, 60);
        Assert.Single(lines);
        Assert.Contains("streaming answer", lines[0]);
    }

    [Fact]
    public void AnswerPreview_WrapsLongLine_ShowingTheBeginning()
    {
        var (renderer, writer) = Live(width: 40);

        renderer.Write(new string('a', 130) + " END");

        var lines = VisibleLines(writer, 40);
        Assert.True(lines.Count >= 3, "the live preview should wrap across rows");
        Assert.StartsWith("aaaa", lines[0]);
        Assert.Contains("END", lines[^1]);
        Assert.All(lines, l => Assert.True(DisplayWidth.Of(l) <= 40));
    }

    [Fact]
    public void AnswerPreview_IsReplacedNotDuplicated_WhenLineCompletes()
    {
        var (renderer, writer) = Live();

        renderer.Write("hello");
        renderer.Write(" world\n");
        renderer.Flush();

        var lines = VisibleLines(writer, 60);
        Assert.Single(lines);
        Assert.Equal("hello world", lines[0].Trim());
    }

    [Fact]
    public void AnswerPreview_ShowsTableBeforeTheBlockEnds()
    {
        var (renderer, writer) = Live();

        renderer.Write("| a | b |\n");
        var mid = VisibleLines(writer, 60);
        Assert.Contains(mid, l => l.Contains('a') && l.Contains('b'));

        renderer.Write("|---|---|\n| 1 | 2 |\n");
        var lines = VisibleLines(writer, 60);
        Assert.Equal(3, lines.Count);
        Assert.Contains(lines, l => l.Contains('a') && l.Contains('b'));
        Assert.Contains(lines, l => l.Contains('1') && l.Contains('2'));

        renderer.Flush();
        var final = VisibleLines(writer, 60);
        Assert.Equal(3, final.Count);
        Assert.Contains(final, l => l.Contains('1') && l.Contains('2'));
    }

    [Fact]
    public void AnswerPreview_ShowsCodeLineWhileFenceIsOpen()
    {
        var (renderer, writer) = Live();

        renderer.Write("```csharp\nvar x = 1;\n");
        var mid = VisibleLines(writer, 60);
        Assert.Contains(mid, l => l.Contains("csharp"));
        Assert.Contains(mid, l => l.Contains("var x = 1;"));

        renderer.Write("```\n");
        renderer.Flush();

        var final = VisibleLines(writer, 60);
        Assert.Contains(final, l => l.StartsWith('┌'));
        Assert.Contains(final, l => l.Contains("var x = 1;"));
        Assert.Contains(final, l => l.StartsWith('└'));
        Assert.Single(final, l => l.Contains("var x = 1;"));
    }

    [Fact]
    public void AnswerPreview_IsCappedToConsoleHeight()
    {
        var (renderer, writer) = Live(width: 40, height: 6);

        renderer.Write(string.Concat(Enumerable.Range(1, 10).Select(i => $"line {i}\n")));

        var lines = VisibleLines(writer, 40);
        Assert.True(lines.Count <= 4, "the preview must not exceed the usable screen height");
        Assert.Contains(lines, l => l.Contains("line 10"));
        Assert.DoesNotContain(lines, l => l.Contains("line 1") && !l.Contains("line 10"));
    }

    [Fact]
    public void AnswerPreview_AdoptsRowsWhenFinalMatches()
    {
        // A paragraph line that streams and then commits unchanged must not be drawn twice.
        var (renderer, writer) = Live();

        renderer.Write("one paragraph");
        renderer.Write("\n");
        renderer.Write("\n");

        var lines = VisibleLines(writer, 60);
        Assert.Single(lines, l => l.Trim().Length > 0);
        Assert.Equal("one paragraph", lines[0].Trim());
    }
}
