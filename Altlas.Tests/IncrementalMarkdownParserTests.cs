using Altlas.Markdown;
using Xunit;

namespace Altlas.Tests;

public class IncrementalMarkdownParserTests
{
    private static List<MarkdownBlock> Completed(IEnumerable<MarkdownBlockEvent> events) =>
        events.Where(e => e.Kind == MarkdownEventKind.Completed).Select(e => e.Block).ToList();

    [Fact]
    public void PendingLine_IsExposedThroughPreviewBeforeNewline()
    {
        var parser = new IncrementalMarkdownParser();

        var events = parser.Write("hello");

        Assert.Empty(events);
        var preview = parser.Preview;
        Assert.NotNull(preview);
        Assert.Equal(MarkdownBlockKind.Paragraph, preview!.Kind);
        Assert.Equal(["hello"], preview.Lines);

        parser.Write(" world");
        Assert.Equal(["hello world"], parser.Preview!.Lines);
    }

    [Fact]
    public void Paragraph_StartsOnFirstNewline_UpdatesOnContinuation_CompletesOnBlank()
    {
        var parser = new IncrementalMarkdownParser();

        var first = parser.Write("first line\n");
        Assert.Equal([MarkdownEventKind.Started], first.Select(e => e.Kind));
        Assert.Equal(MarkdownBlockKind.Paragraph, first[0].Block.Kind);

        var second = parser.Write("second line\n");
        Assert.Equal([MarkdownEventKind.Updated], second.Select(e => e.Kind));
        Assert.Equal(2, second[0].Block.Lines.Count);

        var blank = parser.Write("\n");
        var completed = Completed(blank);
        Assert.Equal(2, completed.Count);
        Assert.Equal(MarkdownBlockKind.Paragraph, completed[0].Kind);
        Assert.Equal(["first line", "second line"], completed[0].Lines);
        Assert.True(completed[0].IsClosed);
        Assert.Equal(MarkdownBlockKind.Blank, completed[1].Kind);
    }

    [Fact]
    public void SingleLineBlocks_CompleteImmediately()
    {
        var parser = new IncrementalMarkdownParser();

        var events = parser.Write("## Heading\n- item\n> quote\n---\n");

        var blocks = Completed(events);
        Assert.Equal(
            [
                MarkdownBlockKind.Heading,
                MarkdownBlockKind.ListItem,
                MarkdownBlockKind.Quote,
                MarkdownBlockKind.HorizontalRule,
            ],
            blocks.Select(b => b.Kind));
        Assert.Equal(2, blocks[0].HeadingLevel);
        Assert.All(blocks, b => Assert.True(b.IsClosed));
    }

    [Fact]
    public void Fence_StreamsCodeLinesAndCompletesOnClose()
    {
        var parser = new IncrementalMarkdownParser();

        var started = parser.Write("```csharp\n");
        Assert.Equal(MarkdownEventKind.Started, started[0].Kind);
        Assert.Equal(MarkdownBlockKind.CodeFence, started[0].Block.Kind);
        Assert.Equal("csharp", started[0].Block.Language);

        var updated = parser.Write("var x = 1;\n");
        Assert.Equal(MarkdownEventKind.Updated, updated[0].Kind);
        Assert.Equal(["var x = 1;"], updated[0].Block.Lines);

        parser.Write("var y = 2");
        Assert.Equal(["var x = 1;", "var y = 2"], parser.Preview!.Lines);

        var closed = parser.Write(";\n```\n");
        var blocks = Completed(closed);
        Assert.Single(blocks);
        Assert.Equal(MarkdownBlockKind.CodeFence, blocks[0].Kind);
        Assert.True(blocks[0].IsClosed);
        Assert.Equal(["var x = 1;", "var y = 2;"], blocks[0].Lines);
        Assert.Null(parser.Preview);
    }

    [Fact]
    public void UnterminatedFence_CompletesOnFlush()
    {
        var parser = new IncrementalMarkdownParser();

        parser.Write("```\nleft open\n");
        var blocks = Completed(parser.Flush());

        Assert.Single(blocks);
        Assert.Equal(MarkdownBlockKind.CodeFence, blocks[0].Kind);
        Assert.True(blocks[0].IsClosed);
        Assert.Equal(["left open"], blocks[0].Lines);
    }

    [Fact]
    public void Table_SeparatorSetsHeaderAndAlignments_EndsAtNextBlock()
    {
        var parser = new IncrementalMarkdownParser();

        var started = parser.Write("| a | b |\n");
        Assert.Equal(MarkdownEventKind.Started, started[0].Kind);
        Assert.Equal(MarkdownBlockKind.Table, started[0].Block.Kind);

        var separator = parser.Write("|:--|--:|\n");
        Assert.Equal(MarkdownEventKind.Updated, separator[0].Kind);
        Assert.True(separator[0].Block.HasHeader);
        Assert.Equal([0, 2], separator[0].Block.Alignments!);

        var row = parser.Write("| 1 | 2 |\n");
        Assert.Equal(MarkdownEventKind.Updated, row[0].Kind);
        Assert.Equal([ "| a | b |", "| 1 | 2 |" ], row[0].Block.Lines);

        var next = parser.Write("after\n");
        var blocks = Completed(next);
        Assert.Single(blocks);
        Assert.Equal(MarkdownBlockKind.Table, blocks[0].Kind);
        Assert.Equal(MarkdownBlockKind.Paragraph, parser.Preview!.Kind);
        var flushed = Completed(parser.Flush());
        Assert.Equal(MarkdownBlockKind.Paragraph, flushed[0].Kind);
    }

    [Fact]
    public void Table_EndsAtBlankLine()
    {
        var parser = new IncrementalMarkdownParser();

        var blocks = Completed(parser.Write("| a | b |\n|---|---|\n| 1 | 2 |\n\nafter\n"));
        Assert.Equal(MarkdownBlockKind.Table, blocks[0].Kind);
        Assert.Equal(MarkdownBlockKind.Blank, blocks[1].Kind);
        var flushed = Completed(parser.Flush());
        Assert.Equal(MarkdownBlockKind.Paragraph, flushed[0].Kind);
    }

    [Fact]
    public void Paragraph_EndsAtBlockStart()
    {
        var parser = new IncrementalMarkdownParser();

        var blocks = Completed(parser.Write("paragraph\n- item\n"));
        Assert.Equal(MarkdownBlockKind.Paragraph, blocks[0].Kind);
        Assert.Equal(["paragraph"], blocks[0].Lines);
        Assert.Equal(MarkdownBlockKind.ListItem, blocks[1].Kind);
    }

    [Fact]
    public void Preview_ClassifiesPartialSpecialLines()
    {
        var parser = new IncrementalMarkdownParser();

        parser.Write("## Head");
        Assert.Equal(MarkdownBlockKind.Heading, parser.Preview!.Kind);
        Assert.Equal(2, parser.Preview.HeadingLevel);

        var events = parser.Write("\n");
        var blocks = Completed(events);
        Assert.Single(blocks);
        Assert.Equal(MarkdownBlockKind.Heading, blocks[0].Kind);

        parser.Write("- it");
        Assert.Equal(MarkdownBlockKind.ListItem, parser.Preview!.Kind);
    }

    [Fact]
    public void Preview_TableIncludesPendingRowAndSeparator()
    {
        var parser = new IncrementalMarkdownParser();

        parser.Write("| a | b |\n");
        parser.Write("| 1 | 2");
        var preview = parser.Preview!;
        Assert.Equal(MarkdownBlockKind.Table, preview.Kind);
        Assert.Equal(["| a | b |", "| 1 | 2"], preview.Lines);

        parser.Write(" |\n");
        // The completed line is now a complete row; the next pending separator still previews.
        parser.Write("|---|---|");
        var separatorPreview = parser.Preview!;
        Assert.True(separatorPreview.HasHeader);
    }

    [Fact]
    public void ChunkBoundaries_ProduceSameCompletedBlocks()
    {
        const string document =
            "# Title\n\nSome **bold** text.\nsecond line\n\n- a\n- b\n\n```csharp\nvar x = 1;\n```\n\n| a | b |\n|---|---|\n| 1 | 2 |\n";

        static List<MarkdownBlock> Run(bool charByChar)
        {
            var parser = new IncrementalMarkdownParser();
            var completed = new List<MarkdownBlock>();

            void Feed(IEnumerable<MarkdownBlockEvent> events) => completed.AddRange(Completed(events));

            if (charByChar)
            {
                foreach (var c in document)
                    Feed(parser.Write(c.ToString()));
            }
            else
            {
                Feed(parser.Write(document));
            }

            Feed(parser.Flush());
            return completed;
        }

        var whole = Run(false);
        var chunked = Run(true);

        Assert.Equal(whole.Count, chunked.Count);
        for (var i = 0; i < whole.Count; i++)
        {
            Assert.Equal(whole[i].Kind, chunked[i].Kind);
            Assert.Equal(whole[i].Raw, chunked[i].Raw);
            Assert.Equal(whole[i].Lines, chunked[i].Lines);
            Assert.Equal(whole[i].HasHeader, chunked[i].HasHeader);
            Assert.Equal(whole[i].Alignments, chunked[i].Alignments);
        }
    }

    [Fact]
    public void CrLf_IsTrimmedFromLines()
    {
        var parser = new IncrementalMarkdownParser();

        var blocks = Completed(parser.Write("line one\r\nline two\r\n"));
        var flushed = Completed(parser.Flush());

        Assert.Empty(blocks);
        Assert.Equal(["line one", "line two"], flushed[0].Lines);
        Assert.DoesNotContain("\r", flushed[0].Raw);
    }
}
