using Altlas.Markdown;
using Altlas.Tui;
using Altlas.Ui;

namespace Altlas.Tests;

public class MarkdownLineConverterTests
{
    // Plain capabilities give ASCII glyphs, so expected text is stable across terminals.
    private static readonly Theme Theme = new(ConsoleCapabilities.Plain);

    private static MarkdownBlock Block(MarkdownBlockKind kind, params string[] lines) =>
        new(kind, lines, string.Join("\n", lines));

    private static string Text(IEnumerable<StyledLine> lines) =>
        string.Join("\n", lines.Select(l => l.Text));

    [Fact]
    public void Heading_StripsMarkersAndUsesHeadingRole()
    {
        var block = Block(MarkdownBlockKind.Heading, "## Build *notes* #");
        var line = Assert.Single(MarkdownLineConverter.Convert(block, Theme, 80));

        Assert.Equal("Build notes", line.Text);
        Assert.All(line.Spans, s => Assert.Equal(TextRole.Heading, s.Role));
        Assert.All(line.Spans, s => Assert.True(s.Style.HasFlag(TextStyle.Bold)));
    }

    [Fact]
    public void NestedBulletsAndOrderedItems_IndentByDepth()
    {
        var nested = Block(MarkdownBlockKind.ListItem, "  - child");
        var ordered = Block(MarkdownBlockKind.ListItem, "3. third");

        Assert.Equal("  - child", Assert.Single(MarkdownLineConverter.Convert(nested, Theme, 80)).Text);
        Assert.Equal("3. third", Assert.Single(MarkdownLineConverter.Convert(ordered, Theme, 80)).Text);
    }

    [Fact]
    public void DoneTask_IsStruckThroughAndMarkedSuccess()
    {
        var block = Block(MarkdownBlockKind.ListItem, "- [x] ship it");
        var line = Assert.Single(MarkdownLineConverter.Convert(block, Theme, 80));

        Assert.Equal("[x] ship it", line.Text);
        Assert.Equal(TextRole.Success, line.Spans[0].Role);
        Assert.True(line.Spans[1].Style.HasFlag(TextStyle.Strike));
    }

    [Fact]
    public void Quote_RepeatsSeparatorPerDepth()
    {
        var block = Block(MarkdownBlockKind.Quote, "> > nested");
        var line = Assert.Single(MarkdownLineConverter.Convert(block, Theme, 80));

        Assert.Equal("| | nested", line.Text);
    }

    [Fact]
    public void OpenCodeFence_HasNoBottomBorderUntilClosed()
    {
        var open = new MarkdownBlock(MarkdownBlockKind.CodeFence, ["var x = 1;"], "", Language: "csharp", IsClosed: false);
        var closed = open with { IsClosed = true };

        var openLines = MarkdownLineConverter.Convert(open, Theme, 80).Select(l => l.Text).ToList();
        var closedLines = MarkdownLineConverter.Convert(closed, Theme, 80).Select(l => l.Text).ToList();

        Assert.Equal(["+ csharp ----+", "| var x = 1; |"], openLines);
        Assert.Equal(openLines.Count + 1, closedLines.Count);
        Assert.Equal("+------------+", closedLines[^1]);
    }

    [Fact]
    public void Table_PadsColumnsAndHonorsRightAlignment()
    {
        var block = new MarkdownBlock(
            MarkdownBlockKind.Table,
            ["| name | qty |", "| a | 7 |", "| bb | 120 |"],
            "",
            HasHeader: true,
            Alignments: [0, 2]);

        var lines = MarkdownLineConverter.Convert(block, Theme, 80).Select(l => l.Text).ToList();

        Assert.Equal(["name| qty", "----+----", "a   |   7", "bb  | 120"], lines);
    }

    [Fact]
    public void Inline_MapsCodeAndLinkRoles()
    {
        var spans = MarkdownLineConverter.Inline("run `dotnet test` or [docs](https://example.com)", TextRole.Body, TextStyle.None);

        Assert.Contains(spans, s => s.Text == "dotnet test" && s.Role == TextRole.Code);
        Assert.Contains(spans, s => s.Text == "(https://example.com)" && s.Role == TextRole.Link);
    }
}
