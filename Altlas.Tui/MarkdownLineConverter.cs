using System.Text.RegularExpressions;
using Altlas.Markdown;
using Altlas.Ui;

namespace Altlas.Tui;

/// <summary>
/// Converts Markdown blocks into styled lines. The same conversion serves the live preview
/// (an open block) and the scrollback (completed blocks), so both look identical.
/// </summary>
public static partial class MarkdownLineConverter
{
    /// <summary>Converts one block. <paramref name="baseRole"/> colors plain text, e.g. muted for thinking.</summary>
    public static IReadOnlyList<StyledLine> Convert(MarkdownBlock block, Theme theme, int width, TextRole baseRole = TextRole.Body)
    {
        var lines = new List<StyledLine>();
        switch (block.Kind)
        {
            case MarkdownBlockKind.Paragraph:
                foreach (var line in block.Lines)
                    lines.AddRange(Wrap(Inline(line, baseRole, TextStyle.None), width));
                break;

            case MarkdownBlockKind.Heading:
                lines.AddRange(Wrap(ConvertHeading(block, width).Spans, width));
                break;

            case MarkdownBlockKind.HorizontalRule:
                lines.Add(StyledLine.Of(Repeat(theme.BoxHorizontal, Math.Max(1, Math.Min(width, 60))), TextRole.Muted));
                break;

            case MarkdownBlockKind.Quote:
                lines.AddRange(Wrap(ConvertQuote(block.Lines.FirstOrDefault() ?? string.Empty, theme).Spans, width));
                break;

            case MarkdownBlockKind.ListItem:
                lines.AddRange(Wrap(ConvertListItem(block.Lines.FirstOrDefault() ?? string.Empty, theme, baseRole).Spans, width));
                break;

            case MarkdownBlockKind.CodeFence:
                lines.AddRange(ConvertCode(block, theme, width));
                break;

            case MarkdownBlockKind.Table:
                lines.AddRange(ConvertTable(block, theme, baseRole));
                break;

            case MarkdownBlockKind.Blank:
                lines.Add(StyledLine.Empty);
                break;
        }

        return lines;
    }

    /// <summary>Splits inline Markdown (emphasis, code spans, links) into styled spans.</summary>
    public static List<StyledSpan> Inline(string text, TextRole role, TextStyle baseStyle)
    {
        var spans = new List<StyledSpan>();
        foreach (var run in MarkdownInline.Parse(text))
        {
            var style = baseStyle;
            var spanRole = role;
            if (run.Style.HasFlag(MarkdownInlineStyle.Code))
            {
                spanRole = TextRole.Code;
            }
            else if (run.Style.HasFlag(MarkdownInlineStyle.Url))
            {
                spanRole = TextRole.Link;
            }

            if (run.Style.HasFlag(MarkdownInlineStyle.Bold))
                style |= TextStyle.Bold;
            if (run.Style.HasFlag(MarkdownInlineStyle.Italic))
                style |= TextStyle.Italic;
            if (run.Style.HasFlag(MarkdownInlineStyle.Strike))
                style |= TextStyle.Strike;

            spans.Add(new StyledSpan(run.Text, spanRole, style));
        }

        return spans;
    }

    private static StyledLine ConvertHeading(MarkdownBlock block, int width)
    {
        var raw = block.Lines.FirstOrDefault() ?? string.Empty;
        var match = HeadingRegex().Match(raw);
        var text = match.Success ? match.Groups[2].Value.Trim() : raw.Trim();
        return new StyledLine(Inline(text, TextRole.Heading, TextStyle.Bold));
    }

    private static StyledLine ConvertQuote(string raw, Theme theme)
    {
        var match = QuoteRegex().Match(raw);
        var depth = match.Success ? match.Groups[1].Value.Count(c => c == '>') : 1;
        var text = match.Success ? match.Groups[2].Value : raw;

        var spans = new List<StyledSpan>();
        for (var i = 0; i < depth; i++)
            spans.Add(new StyledSpan(theme.Separator, TextRole.Muted));
        spans.AddRange(Inline(text, TextRole.Quote, TextStyle.Italic));
        return new StyledLine(spans);
    }

    private static StyledLine ConvertListItem(string raw, Theme theme, TextRole baseRole)
    {
        var spans = new List<StyledSpan>();

        var task = TaskRegex().Match(raw);
        if (task.Success)
        {
            var indent = task.Groups[1].Value.Length / 2;
            var done = task.Groups[2].Value is "x" or "X";
            spans.Add(new StyledSpan(Repeat("  ", indent) + (done ? theme.TaskDone : theme.TaskOpen), done ? TextRole.Success : TextRole.Muted));
            spans.AddRange(Inline(task.Groups[3].Value, baseRole, done ? TextStyle.Strike : TextStyle.None));
            return new StyledLine(spans);
        }

        var ordered = OrderedRegex().Match(raw);
        if (ordered.Success)
        {
            var indent = ordered.Groups[1].Value.Length / 2;
            spans.Add(new StyledSpan(Repeat("  ", indent) + ordered.Groups[2].Value + ". ", TextRole.Accent));
            spans.AddRange(Inline(ordered.Groups[3].Value, baseRole, TextStyle.None));
            return new StyledLine(spans);
        }

        var bullet = BulletRegex().Match(raw);
        if (bullet.Success)
        {
            var depth = bullet.Groups[1].Value.Length / 2;
            spans.Add(new StyledSpan(Repeat("  ", depth) + theme.BulletAt(depth), TextRole.Accent));
            spans.AddRange(Inline(bullet.Groups[2].Value, baseRole, TextStyle.None));
            return new StyledLine(spans);
        }

        return new StyledLine(Inline(raw.Trim(), baseRole, TextStyle.None));
    }

    private static IEnumerable<StyledLine> ConvertCode(MarkdownBlock block, Theme theme, int width)
    {
        // Draw a full box: top border with the language label, one bar per line, and a bottom
        // border once the fence closes. The border only fits when measured in display columns.
        var contentWidth = block.Lines.Count == 0 ? 0 : block.Lines.Max(DisplayWidth.Of);
        var boxWidth = Math.Min(Math.Max(contentWidth + 4, 6), Math.Max(6, width));
        var inner = Math.Max(1, boxWidth - 4);

        var label = string.IsNullOrWhiteSpace(block.Language) ? string.Empty : " " + block.Language.Trim() + " ";
        label = theme.Truncate(label, Math.Max(0, boxWidth - 2));
        var topFill = Math.Max(0, boxWidth - 2 - DisplayWidth.Of(label));
        yield return StyledLine.Of(
            theme.BoxTopLeft + label + Repeat(theme.BoxHorizontal, topFill) + theme.BoxTopRight,
            TextRole.Muted);

        foreach (var line in block.Lines)
        {
            var text = theme.Truncate(line, inner);
            var padding = Math.Max(0, inner - DisplayWidth.Of(text));
            yield return new StyledLine([
                new StyledSpan(theme.BoxVertical + " ", TextRole.Muted),
                new StyledSpan(text, TextRole.Code),
                new StyledSpan(new string(' ', padding) + " " + theme.BoxVertical, TextRole.Muted),
            ]);
        }

        if (block.IsClosed)
            yield return StyledLine.Of(
                theme.BoxBottomLeft + Repeat(theme.BoxHorizontal, Math.Max(0, boxWidth - 2)) + theme.BoxBottomRight,
                TextRole.Muted);
    }

    private static IEnumerable<StyledLine> ConvertTable(MarkdownBlock block, Theme theme, TextRole baseRole)
    {
        var rows = block.Lines.Select(SplitCells).ToList();
        var columns = rows.Count == 0 ? 0 : rows.Max(r => r.Count);
        if (columns == 0)
            yield break;

        var widths = new int[columns];
        foreach (var row in rows)
        {
            for (var c = 0; c < row.Count; c++)
                widths[c] = Math.Max(widths[c], DisplayWidth.Of(PlainText(row[c])));
        }

        for (var r = 0; r < rows.Count; r++)
        {
            var isHeader = block.HasHeader && r == 0;
            var spans = new List<StyledSpan>();
            for (var c = 0; c < columns; c++)
            {
                if (c > 0)
                    spans.Add(new StyledSpan(theme.Separator, TextRole.Muted));

                var cell = c < rows[r].Count ? rows[r][c] : string.Empty;
                var pad = widths[c] - DisplayWidth.Of(PlainText(cell));
                var alignment = block.Alignments is { } a && c < a.Count ? a[c] : 0;
                var (left, right) = alignment switch
                {
                    2 => (pad, 0),
                    1 => (pad / 2, pad - pad / 2),
                    _ => (0, pad),
                };

                if (left > 0)
                    spans.Add(new StyledSpan(new string(' ', left), baseRole));
                spans.AddRange(Inline(cell, isHeader ? TextRole.Heading : baseRole, isHeader ? TextStyle.Bold : TextStyle.None));
                if (right > 0)
                    spans.Add(new StyledSpan(new string(' ', right), baseRole));
            }

            yield return new StyledLine(spans);

            if (isHeader)
            {
                // The cross must sit on the same column as the row separator ("│ ") so the rule
                // lines up with the columns above and below it.
                var rule = string.Concat(widths.Select((w, c) =>
                    (c > 0 ? theme.BoxCross + theme.BoxHorizontal : string.Empty) +
                    Repeat(theme.BoxHorizontal, w)));
                yield return StyledLine.Of(rule, TextRole.Muted);
            }
        }
    }

    private static List<string> SplitCells(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.StartsWith('|'))
            trimmed = trimmed[1..];
        if (trimmed.EndsWith('|'))
            trimmed = trimmed[..^1];
        return trimmed.Split('|').Select(c => c.Trim()).ToList();
    }

    private static string PlainText(string markdown) =>
        string.Concat(MarkdownInline.Parse(markdown).Select(r => r.Text));

    private static string Repeat(string text, int count) =>
        count <= 0 ? string.Empty : string.Concat(Enumerable.Repeat(text, count));

    /// <summary>
    /// Breaks styled spans into lines that fit <paramref name="width"/> display columns, keeping
    /// per-span roles. Wrapping happens after inline parsing, so markup markers never split.
    /// </summary>
    private static List<StyledLine> Wrap(IReadOnlyList<StyledSpan> spans, int width)
    {
        var text = string.Concat(spans.Select(span => span.Text));
        if (width <= 0 || DisplayWidth.Of(text) <= width)
            return [new StyledLine(spans)];

        var starts = new int[spans.Count];
        var offset = 0;
        for (var i = 0; i < spans.Count; i++)
        {
            starts[i] = offset;
            offset += spans[i].Text.Length;
        }

        var lines = new List<StyledLine>();
        foreach (var segment in TextWrap.Segments(text, width, width))
        {
            var segmentEnd = segment.Start + segment.Length;
            var lineSpans = new List<StyledSpan>();
            for (var i = 0; i < spans.Count; i++)
            {
                var span = spans[i];
                var spanStart = starts[i];
                var from = Math.Max(segment.Start, spanStart);
                var to = Math.Min(segmentEnd, spanStart + span.Text.Length);
                if (to <= from)
                    continue;

                lineSpans.Add(new StyledSpan(span.Text[(from - spanStart)..(to - spanStart)], span.Role, span.Style));
            }

            lines.Add(new StyledLine(lineSpans));
        }

        return lines;
    }

    [GeneratedRegex(@"^\s*(#{1,6})\s+(.+?)\s*#*\s*$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^\s*((?:>\s?)+)\s?(.*)$")]
    private static partial Regex QuoteRegex();

    [GeneratedRegex(@"^(\s*)[-*+]\s+\[([ xX])\]\s+(.+)$")]
    private static partial Regex TaskRegex();

    [GeneratedRegex(@"^(\s*)(\d+)[.)]\s+(.+)$")]
    private static partial Regex OrderedRegex();

    [GeneratedRegex(@"^(\s*)[-*+]\s+(.+)$")]
    private static partial Regex BulletRegex();
}
