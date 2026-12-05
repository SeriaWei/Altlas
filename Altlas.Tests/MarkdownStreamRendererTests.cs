using Altlas.Ui;
using Xunit;

namespace Altlas.Tests;

public class MarkdownStreamRendererTests
{
    private static string Render(string chunk, bool ansi = false)
    {
        var writer = new StringWriter();
        var renderer = new MarkdownStreamRenderer(writer, new Theme(ConsoleCapabilities.Plain), ansi);
        renderer.Write(chunk);
        renderer.Flush();
        return Ansi.Strip(writer.ToString());
    }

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
    public void Heading_IsNotPrefixedWithHashes()
    {
        var text = Render("## Section title\n");

        Assert.Contains("Section title", text);
        Assert.DoesNotContain("##", text);
    }

    [Fact]
    public void Bullet_IsConverted()
    {
        var text = Render("- first\n- second\n");

        Assert.Contains("first", text);
        Assert.Contains("second", text);
        Assert.DoesNotContain("- first", text);
    }

    [Fact]
    public void FencedCodeBlock_IsPassedThroughVerbatim()
    {
        var text = Render("```csharp\nvar x = 1;\n```\n");

        Assert.Contains("var x = 1;", text);
        Assert.Contains("csharp", text);
    }

    [Fact]
    public void MarkdownInsideCodeBlock_IsNotStyled()
    {
        var text = Render("```\n- not a bullet\n**not bold**\n```\n");

        Assert.Contains("- not a bullet", text);
        Assert.Contains("**not bold**", text);
    }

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
    public void InlineCode_IsPreserved()
    {
        var text = Render("call `DoThing()` now\n");

        Assert.Contains("`DoThing()`", text);
    }

    [Fact]
    public void AnsiOff_EmitsNoEscapeSequences()
    {
        var writer = new StringWriter();
        var renderer = new MarkdownStreamRenderer(writer, new Theme(ConsoleCapabilities.Plain), false);
        renderer.Write("**bold** `code` # Heading\n- item\n");
        renderer.Flush();

        Assert.False(writer.ToString().Contains('\u001b'));
    }

    [Fact]
    public void AnsiOn_EmitsEscapeSequences()
    {
        var writer = new StringWriter();
        var renderer = new MarkdownStreamRenderer(writer, new Theme(ConsoleCapabilities.Plain), true);
        renderer.Write("**bold**\n");
        renderer.Flush();

        Assert.Contains("\x1b[", writer.ToString());
    }

    [Fact]
    public void UnterminatedFence_IsClosedOnFlush()
    {
        var text = Render("```\nleft open\n");

        Assert.Contains("left open", text);
    }
}