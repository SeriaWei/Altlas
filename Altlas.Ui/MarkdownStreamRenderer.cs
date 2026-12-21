using System.Text;
using System.Text.RegularExpressions;
using Altlas.Markdown;

namespace Altlas.Ui;

/// <summary>
/// Incremental Markdown renderer for streamed assistant output.
///
/// <see cref="IncrementalMarkdownParser"/> folds the stream into blocks. A block that can no
/// longer change is rendered once into the scrollback; the open tail block (plus the
/// unterminated trailing line) is drawn as a multi-row in-place preview and replaced as it
/// grows. That keeps paragraphs, tables and code fences visible token by token instead of
/// appearing a whole line or block at a time, without re-rendering finished content.
///
/// Fenced code blocks are drawn as a box carrying the language label and line numbers, with
/// the code itself coloured by <see cref="SyntaxHighlighter"/>. Wrapping is measured in
/// terminal cells (<see cref="DisplayWidth"/>), so a Chinese paragraph or a table of CJK
/// values lines up instead of overflowing the console.
/// </summary>
public sealed partial class MarkdownStreamRenderer
{
    /// <summary>Width used when the caller does not know the console width.</summary>
    private const int DefaultWidth = ConsoleCapabilities.PreferredWidth;

    private const int MinWidth = 30;
    private const int MinColumnWidth = 4;

    /// <summary>
    /// Cells a code line spends on decoration: the two borders, the one-space padding on
    /// either side, the line-number gutter and the gap after it.
    /// </summary>
    private const int CodePaddingWidth = 9;

    /// <summary>Digits reserved for the code block's line-number gutter.</summary>
    private const int GutterDigits = 3;

    private readonly TextWriter _out;
    private readonly Theme _theme;
    private readonly bool _ansi;
    private readonly bool _dim;
    private readonly int _width;
    private readonly int _height;

    /// <summary>
    /// When true, the open tail block is drawn as a provisional multi-row preview and
    /// rewritten in place as chunks arrive. Requires ANSI so the preview can be erased.
    /// </summary>
    private readonly bool _live;

    private readonly IncrementalMarkdownParser _parser = new();

    private bool _previewVisible;
    private int _previewRows;
    private List<string>? _previewLines;
    private long _previewLastDrawTicks;

    /// <summary>
    /// Minimum time between redraws that only change the last preview row. Reasoning and
    /// answer text arrive several times per frame; rewriting the row on every token is what
    /// makes the in-place preview visibly flicker.
    /// </summary>
    private const int PreviewIntervalMs = 60;

    private bool _lastLineWasBlank;

    /// <param name="output">Destination for rendered text.</param>
    /// <param name="theme">Glyph set for the active console.</param>
    /// <param name="ansi">True when SGR escape sequences may be emitted.</param>
    /// <param name="width">Usable console width in cells; 0 or less disables wrapping.</param>
    /// <param name="dim">Renders the whole stream dim (used for the reasoning block).</param>
    /// <param name="live">
    /// Draws the open tail block as a provisional preview as it arrives. Requires ANSI so the
    /// preview can be erased when it grows or completes.
    /// </param>
    /// <param name="height">
    /// Usable console height in rows; caps the preview so an in-place redraw never exceeds the
    /// screen. 0 or less uses a conservative default.
    /// </param>
    public MarkdownStreamRenderer(
        TextWriter output,
        Theme theme,
        bool ansi,
        int width = DefaultWidth,
        bool dim = false,
        bool live = false,
        int height = 0)
    {
        _out = output;
        _theme = theme;
        _ansi = ansi;
        _dim = dim;
        _live = live && ansi;
        _width = width <= 0 ? 0 : Math.Max(MinWidth, width);
        _height = height;
    }

    /// <summary>Feeds a chunk of Markdown text, rendering completed blocks and updating the preview.</summary>
    public void Write(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
            return;

        var events = _parser.Write(chunk);
        ApplyEvents(events);
        UpdatePreview();
    }

    /// <summary>Emits whatever is still buffered (partial line, pending table, open fence).</summary>
    public void Flush()
    {
        var events = _parser.Flush();
        ApplyEvents(events);
        UpdatePreview();
        CommitPreview();

        // A finished block must not carry its blank-line memory into the next one: the next
        // stream starts on whatever the renderer left behind, not on this one's last line.
        _lastLineWasBlank = false;

        _out.Flush();
    }

    // --------------------------------------------------------------- streaming

    private void ApplyEvents(IReadOnlyList<MarkdownBlockEvent> events)
    {
        foreach (var ev in events)
        {
            if (ev.Kind != MarkdownEventKind.Completed)
                continue;

            RenderFinalBlock(ev.Block);
        }
    }

    /// <summary>
    /// Renders the open tail block into a provisional preview. The preview is capped to the
    /// console height and rewritten in place, so a long stream keeps moving without pushing
    /// unfinished rows into the scrollback.
    /// </summary>
    private void UpdatePreview()
    {
        if (!_live)
            return;

        var block = _parser.Preview;
        if (block is null)
        {
            CommitPreview();
            return;
        }

        var lines = RenderBlockLines(block, preview: true, maxRows: PreviewMaxRows);
        if (lines.Count == 0)
        {
            CommitPreview();
            return;
        }

        if (_previewVisible && _previewLines is not null && lines.SequenceEqual(_previewLines))
            return;

        // A new row, or a change above the last row, is structural: draw it immediately.
        // Token-by-token growth only rewrites the last row, so it is coalesced to a frame
        // rate instead of clearing and redrawing the same cells on every token.
        var onlyTailChanged = _previewVisible &&
                              _previewLines is not null &&
                              lines.Count == _previewLines.Count &&
                              PrefixEqual(lines, _previewLines, Math.Max(0, lines.Count - 1));

        if (onlyTailChanged &&
            Environment.TickCount64 - _previewLastDrawTicks < PreviewIntervalMs)
        {
            return;
        }

        DrawPreview(lines);
    }

    /// <summary>
    /// Writes the preview, rewriting only the rows that changed since the previous draw.
    /// The cursor is parked one row below the preview, so moving up by the number of
    /// unchanged trailing rows lands exactly on the first row that must be replaced.
    /// </summary>
    private void DrawPreview(List<string> lines)
    {
        var common = _previewVisible && _previewLines is not null
            ? CommonPrefixLength(_previewLines, lines)
            : 0;

        var up = _previewVisible ? _previewRows - common : 0;

        // Apply the whole redraw as one terminal frame where the terminal supports it.
        _out.Write(Ansi.SynchronizedUpdateBegin);

        if (up > 0)
            _out.Write($"\x1b[{up}A");

        _out.Write('\r');

        // Overwrite the changed rows first and clear their tails afterwards. Clearing the
        // whole area before drawing shows a blank frame on every token, which is exactly
        // what makes an in-place preview flicker.
        for (var i = common; i < lines.Count; i++)
        {
            _out.Write(lines[i]);
            _out.Write(Ansi.ClearToEndOfLine);
            _out.Write('\n');
        }

        // If the new preview is shorter than the old one, clear the leftover rows one by
        // one. ED0 (ESC[J) is deliberately avoided: it erases to the end of the entire
        // screen, which in the fixed-box layout would wipe the input box below the scroll
        // region as well.
        if (lines.Count < _previewRows)
        {
            for (var r = lines.Count; r < _previewRows; r++)
            {
                _out.Write('\r');
                _out.Write(Ansi.ClearToEndOfLine);
                if (r < _previewRows - 1)
                    _out.Write('\n');
            }

            var back = _previewRows - 1 - lines.Count;
            if (back > 0)
                _out.Write($"\x1b[{back}A");
            _out.Write('\r');
        }

        _out.Write(Ansi.SynchronizedUpdateEnd);

        _previewVisible = true;
        _previewRows = lines.Count;
        _previewLines = lines;
        _previewLastDrawTicks = Environment.TickCount64;
        _out.Flush();
    }

    private static bool PrefixEqual(List<string> a, List<string> b, int count)
    {
        for (var i = 0; i < count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    private static int CommonPrefixLength(List<string> a, List<string> b)
    {
        var limit = Math.Min(a.Count, b.Count);
        var i = 0;
        while (i < limit && string.Equals(a[i], b[i], StringComparison.Ordinal))
            i++;

        return i;
    }

    private int PreviewMaxRows => _height > 0 ? Math.Max(1, _height - 2) : 20;

    /// <summary>
    /// Erases the provisional preview and leaves the cursor at the start of its first row.
    /// The renderer always leaves the cursor one row below the preview, so moving up
    /// <see cref="_previewRows"/> rows lands exactly on the first preview row.
    /// </summary>
    private void CommitPreview()
    {
        if (!_previewVisible)
            return;

        _out.Write(Ansi.SynchronizedUpdateBegin);
        if (_previewRows > 0)
        {
            _out.Write($"\x1b[{_previewRows}A\r");
            for (var r = 0; r < _previewRows; r++)
            {
                _out.Write(Ansi.ClearToEndOfLine);
                if (r < _previewRows - 1)
                    _out.Write('\n');
            }

            if (_previewRows > 1)
                _out.Write($"\x1b[{_previewRows - 1}A");
            _out.Write('\r');
        }

        _out.Write(Ansi.SynchronizedUpdateEnd);
        _out.Flush();
        _previewVisible = false;
        _previewRows = 0;
        _previewLines = null;
    }

    private void RenderFinalBlock(MarkdownBlock block)
    {
        if (block.Kind == MarkdownBlockKind.Blank)
        {
            CommitPreview();

            if (!_lastLineWasBlank)
                _out.WriteLine();

            _lastLineWasBlank = true;
            return;
        }

        var lines = RenderBlockLines(block, preview: false, maxRows: 0);

        // Bring the already-visible rows up to the final rendering with the same
        // row-by-row diff, then adopt them as final content. Erasing the preview and
        // rewriting the whole block here is what made every paragraph end flash.
        if (_previewVisible && _previewLines is not null && lines.Count > 0)
        {
            if (!lines.SequenceEqual(_previewLines))
                DrawPreview(lines);

            _previewVisible = false;
            _previewRows = 0;
            _previewLines = null;
        }
        else
        {
            CommitPreview();

            foreach (var line in lines)
                _out.WriteLine(line);
        }

        _lastLineWasBlank = false;
    }

    // ------------------------------------------------------------- block render

    /// <summary>
    /// Renders a block into terminal lines (already styled, without trailing newlines).
    /// Both the final output and the live preview go through this path so they can be
    /// compared line by line.
    /// </summary>
    private List<string> RenderBlockLines(MarkdownBlock block, bool preview, int maxRows)
    {
        var lines = new List<string>();

        switch (block.Kind)
        {
            case MarkdownBlockKind.Paragraph:
            {
                var start = preview && maxRows > 0 && block.Lines.Count > maxRows
                    ? block.Lines.Count - maxRows
                    : 0;

                for (var i = start; i < block.Lines.Count; i++)
                    RenderRawLineTo(lines, block.Lines[i]);

                break;
            }

            case MarkdownBlockKind.Heading:
            case MarkdownBlockKind.HorizontalRule:
            case MarkdownBlockKind.Quote:
            case MarkdownBlockKind.ListItem:
                if (block.Lines.Count > 0)
                    RenderRawLineTo(lines, block.Lines[0]);
                break;

            case MarkdownBlockKind.CodeFence:
                RenderFenceTo(lines, block, preview, maxRows);
                break;

            case MarkdownBlockKind.Table:
                RenderTableTo(lines, block, preview, maxRows);
                break;
        }

        if (maxRows > 0 && lines.Count > maxRows)
            lines = lines.GetRange(lines.Count - maxRows, maxRows);

        return lines;
    }

    private void RenderRawLineTo(List<string> output, string rawLine)
    {
        var trimmed = rawLine.TrimEnd('\r');
        var block = Classify(trimmed)
                    ?? new LineBlock(string.Empty, string.Empty, trimmed, InlineStyle.None, null, false,
                        BlockKind.Text);

        RenderBlockToLines(output, block);
    }

    /// <summary>
    /// Writes one block: its indent, its marker, then the inline Markdown wrapped to the
    /// console width. A wrapped quote keeps repeating its marker; a list item gets a hanging
    /// indent instead, so a continuation reads as part of the same item rather than as a new
    /// bullet.
    /// </summary>
    private void RenderBlockToLines(List<string> output, LineBlock block)
    {
        var indent = block.Indent;
        var marker = block.Marker;
        var hanging = block.PrefixWidth;
        var available = _width <= 0 ? 0 : Math.Max(MinWidth - hanging, _width - hanging);

        var continuation = block.RepeatMarker && marker.Length > 0
            ? indent + marker
            : new string(' ', hanging);

        if (!_ansi)
        {
            // Plain output keeps the source markup and needs no column arithmetic.
            var plain = available <= 0
                ? new List<string> { block.Body }
                : TextWrap.Lines(block.Body, available, available);

            for (var i = 0; i < plain.Count; i++)
                output.Add((i == 0 ? indent + marker : continuation) + plain[i]);

            return;
        }

        var runs = InlineMarkdown.Parse(block.Body, block.Style);

        if (block.Kind == BlockKind.Heading)
            runs = runs.Select(run => run with { Style = run.Style | InlineStyle.Bold }).ToList();

        var wrapped = available <= 0
            ? new List<List<InlineRun>> { runs }
            : InlineMarkdown.Wrap(runs, available, available);

        for (var i = 0; i < wrapped.Count; i++)
        {
            var sb = new StringBuilder();

            if (i == 0)
            {
                sb.Append(indent);
                sb.Append(marker.Length == 0 ? string.Empty : PaintPrefix(marker, block.GlyphStyle));
            }
            else
            {
                sb.Append(block.RepeatMarker ? PaintPrefix(continuation, block.GlyphStyle) : continuation);
            }

            sb.Append(InlineMarkdown.Render(wrapped[i], _ansi, _dim));
            output.Add(sb.ToString());
        }
    }

    /// <summary>What a line looks like: how much of it is decoration and how it is styled.</summary>
    /// <param name="Indent">Leading whitespace, never styled - colouring it paints a block of empty space.</param>
    /// <param name="Marker">The glyph that identifies the block ("• ", "1. ", "│ "), already ending in its trailing space.</param>
    /// <param name="RepeatMarker">True only for a block quote, whose every line reopens the marker; a list item instead indents.</param>
    private readonly record struct LineBlock(
        string Indent,
        string Marker,
        string Body,
        InlineStyle Style,
        string? GlyphStyle,
        bool RepeatMarker,
        BlockKind Kind)
    {
        /// <summary>Cells the marker and indent occupy, i.e. what the body loses from the line.</summary>
        public int PrefixWidth => DisplayWidth.Of(Indent) + DisplayWidth.Of(Marker);
    }

    private enum BlockKind
    {
        Text,
        Quote,
        Bullet,
        Ordered,
        Task,
        Heading,
    }

    /// <summary>
    /// Recognises the line shapes that carry decoration. Returns null for ordinary paragraph
    /// text, which is emitted verbatim.
    /// </summary>
    private LineBlock? Classify(string trimmed)
    {
        if (HeadingRegex().Match(trimmed) is { Success: true } heading)
        {
            var level = heading.Groups[1].Value.Length;
            var body = ClosingHashesRegex().Replace(heading.Groups[2].Value, string.Empty).TrimEnd();
            var marker = HeadingMarker(level);
            var style = InlineStyle.Bold | (level >= 3 ? InlineStyle.Accent : InlineStyle.None);

            return new LineBlock(string.Empty, marker.Length == 0 ? string.Empty : marker + " ",
                body, style, "2", false, BlockKind.Heading);
        }

        if (HorizontalRuleRegex().IsMatch(trimmed))
        {
            var rule = new string(_theme.Horizontal, Math.Min(40, Math.Max(10, _width)));
            return new LineBlock(string.Empty, string.Empty, rule, InlineStyle.Muted, null, false, BlockKind.Text);
        }

        if (QuoteRegex().Match(trimmed) is { Success: true } quote)
        {
            var depth = quote.Groups[1].Value.Count(c => c == '>');
            var marker = string.Concat(Enumerable.Repeat(_theme.Separator, Math.Max(1, depth)));

            return new LineBlock(string.Empty, marker, quote.Groups[2].Value, InlineStyle.Muted, null, true,
                BlockKind.Quote);
        }

        if (TaskRegex().Match(trimmed) is { Success: true } task)
        {
            var done = task.Groups[2].Value is "x" or "X";
            var depth = Depth(task.Groups[1].Value);
            var marker = done ? _theme.TaskDone : _theme.TaskOpen;

            // A finished item is dimmed; an open one keeps its colour so the remaining work is
            // what catches the eye. Continuation lines hang under the text, not a new checkbox.
            return new LineBlock(new string(' ', depth * 2), marker, task.Groups[3].Value,
                done ? InlineStyle.Muted : InlineStyle.None, done ? "2" : "36", false, BlockKind.Task);
        }

        if (BulletRegex().Match(trimmed) is { Success: true } bullet)
        {
            var depth = Depth(bullet.Groups[1].Value);
            var marker = _theme.BulletAt(depth).TrimEnd() + " ";

            return new LineBlock(new string(' ', depth * 2), marker, bullet.Groups[3].Value,
                InlineStyle.None, "36", false, BlockKind.Bullet);
        }

        if (OrderedListRegex().Match(trimmed) is { Success: true } ordered)
        {
            var depth = Depth(ordered.Groups[1].Value);
            var marker = ordered.Groups[2].Value + ". ";

            return new LineBlock(new string(' ', depth * 2), marker, ordered.Groups[3].Value,
                InlineStyle.None, "36", false, BlockKind.Ordered);
        }

        return null;
    }

    /// <summary>Glyph identifying a heading level, or nothing when only ASCII is available.</summary>
    private string HeadingMarker(int level) =>
        _theme.Unicode
            ? (level <= 2 ? "\u25a0" : "\u25aa")
            : string.Empty;

    /// <summary>Nesting level of a list item, from its leading whitespace.</summary>
    private static int Depth(string indent)
    {
        var spaces = 0;
        foreach (var c in indent)
            spaces += c == '\t' ? 4 : 1;

        return Math.Min(3, spaces / 2);
    }

    // ------------------------------------------------------------- code blocks

    private string BuildFenceTop(string language)
    {
        var total = _width;
        var label = string.IsNullOrEmpty(language) ? "code" : language;

        // ┌─ csharp ─────────────┐
        var rest = total - 5 - DisplayWidth.Of(label);

        if (rest < 1)
        {
            // A label longer than the box: keep the box intact and clip the label.
            label = _theme.Truncate(label, Math.Max(1, total - 6));
            rest = Math.Max(1, total - 5 - DisplayWidth.Of(label));
        }

        var line = new StringBuilder();
        line.Append(_theme.BoxTopLeft)
            .Append(_theme.BoxHorizontal)
            .Append(' ')
            .Append(label)
            .Append(' ')
            .Append(new string(_theme.BoxHorizontal[0], rest))
            .Append(_theme.BoxTopRight);

        return PaintFrame(line.ToString());
    }

    private void RenderFenceTo(List<string> output, MarkdownBlock block, bool preview, int maxRows)
    {
        var language = block.Language;
        var marker = block.FenceMarker;
        var start = preview && maxRows > 0 && block.Lines.Count > maxRows
            ? block.Lines.Count - maxRows
            : 0;

        if (_width <= 0)
        {
            output.Add(PaintFrame($"``` {language}".TrimEnd()));

            for (var i = start; i < block.Lines.Count; i++)
                output.Add(Style(block.Lines[i].TrimEnd(), Ansi.Dim));

            if (!preview)
                output.Add(PaintFrame(marker));

            return;
        }

        output.Add(BuildFenceTop(language));

        for (var i = start; i < block.Lines.Count; i++)
        {
            var lineNumber = i + 1;
            var content = block.Lines[i].TrimEnd();

            // Past the gutter's budget the number simply widens - clipping it would make two
            // different lines look identical - and the text column shrinks to match, so the
            // right border still lands in one column for every row of this line.
            var gutter = lineNumber.ToString().PadLeft(GutterDigits);
            var inner = Math.Max(10, _width - CodePaddingWidth - Math.Max(0, gutter.Length - GutterDigits));
            var colors = SyntaxHighlighter.BuildColors(content, language);

            var segments = content.Length == 0
                ? new List<TextRange> { new(0, 0) }
                : TextWrap.Segments(content, inner, inner);

            var blank = new string(' ', gutter.Length);

            for (var s = 0; s < segments.Count; s++)
            {
                var segment = segments[s];
                var text = segment.Slice(content);
                var cells = DisplayWidth.Of(text);

                // The padding exists to keep the right border in the same column on every row;
                // a segment that already overflows simply gets none.
                var padding = new string(' ', Math.Max(0, inner - cells));

                // Continuation lines of a wrapped code line keep the gutter blank so the numbers
                // still point at the first physical line.
                var numbers = s == 0 ? gutter : blank;

                var sb = new StringBuilder();
                sb.Append(PaintFrame(_theme.BoxVertical))
                    .Append(' ')
                    .Append(numbers)
                    .Append("  ")
                    .Append(StyledCode(content, segment, colors))
                    .Append(padding)
                    .Append(' ')
                    .Append(PaintFrame(_theme.BoxVertical));

                output.Add(sb.ToString());
            }
        }

        if (!preview)
        {
            var bottom = _theme.BoxBottomLeft
                         + new string(_theme.BoxHorizontal[0], Math.Max(1, _width - 2))
                         + _theme.BoxBottomRight;
            output.Add(PaintFrame(bottom));
        }
    }

    /// <summary>
    /// Renders one wrapped segment of a code line: coloured per character when the language
    /// is known, plain dim text otherwise.
    /// </summary>
    private string StyledCode(string content, TextRange segment, string?[]? colors)
    {
        var text = segment.Slice(content);

        if (colors is null)
            return Style(text, Ansi.Dim);

        if (!_ansi)
            return text;

        var sb = new StringBuilder(text.Length + 32);
        var index = segment.Start;
        var end = segment.Start + segment.Length;

        while (index < end)
        {
            var color = index < colors.Length ? colors[index] : null;
            var stop = index + 1;

            while (stop < end && (stop < colors.Length ? colors[stop] : null) == color)
                stop++;

            var run = content[index..stop];
            sb.Append(color is null
                ? (_dim ? Ansi.Dim(run) : run)
                : Ansi.Wrap(run, _dim ? "2;" + color : color));

            index = stop;
        }

        return sb.ToString();
    }

    // --------------------------------------------------------------------- tables

    private void RenderTableTo(List<string> output, MarkdownBlock block, bool preview, int maxRows)
    {
        if (block.Lines.Count == 0)
            return;

        var rows = block.Lines.Select(r => ParseTableRow(r).Select(ParseCell).ToList()).ToList();

        if (preview && maxRows > 0 && rows.Count > maxRows)
        {
            if (block.HasHeader && maxRows > 1)
            {
                var trimmed = new List<List<List<InlineRun>>> { rows[0] };
                trimmed.AddRange(rows.Skip(rows.Count - (maxRows - 1)));
                rows = trimmed;
            }
            else
            {
                rows = rows.Skip(rows.Count - maxRows).ToList();
            }
        }

        var alignments = block.Alignments?.ToArray();
        var hasHeader = block.HasHeader;

        var columns = rows.Max(r => r.Count);
        if (columns == 0)
            return;

        var widths = new int[columns];
        foreach (var row in rows)
            for (var i = 0; i < row.Count; i++)
                widths[i] = Math.Max(widths[i], InlineMarkdown.PlainWidth(row[i]));

        FitColumns(widths);

        for (var r = 0; r < rows.Count; r++)
        {
            var isHeader = hasHeader && r == 0;
            output.Add(RenderTableRow(rows[r], widths, alignments, isHeader));

            if (isHeader)
                output.Add(PaintFrame(TableRule(widths)));
        }
    }

    /// <summary>
    /// Shrinks the widest columns until the table fits the console. A table that cannot fit
    /// even at the minimum column width is left to overflow rather than losing every column.
    /// </summary>
    private void FitColumns(int[] widths)
    {
        if (_width <= 0)
            return;

        // Each column costs its content plus " x " padding, and there is one separator per
        // column boundary.
        var total = widths.Sum() + (widths.Length * 3) + 1;
        if (total <= _width)
            return;

        while (total > _width)
        {
            var widest = 0;
            for (var i = 1; i < widths.Length; i++)
                if (widths[i] > widths[widest])
                    widest = i;

            if (widths[widest] <= MinColumnWidth)
                break;

            widths[widest]--;
            total--;
        }
    }

    private string RenderTableRow(
        IReadOnlyList<List<InlineRun>> cells, int[] widths, int[]? alignments, bool header)
    {
        var sb = new StringBuilder();

        // The row is drawn as cells separated by the vertical border: "│ a  │ b  │"
        sb.Append(PaintFrame(_theme.BoxVertical));

        for (var i = 0; i < widths.Length; i++)
        {
            var runs = i < cells.Count ? cells[i] : new List<InlineRun>();

            // The header is bold, and the width is measured on the text that is actually
            // printed so the remaining columns stay aligned.
            var styled = header
                ? runs.Select(run => run with { Style = run.Style | InlineStyle.Bold }).ToList()
                : runs;

            styled = InlineMarkdown.Truncate(styled, widths[i], _theme.Ellipsis);

            var padding = Math.Max(0, widths[i] - InlineMarkdown.PlainWidth(styled));
            var alignment = alignments is not null && i < alignments.Length ? alignments[i] : 0;

            var left = alignment switch
            {
                1 => padding / 2,
                2 => padding,
                _ => 0,
            };

            sb.Append(' ').Append(new string(' ', left))
              .Append(InlineMarkdown.Render(styled, _ansi, _dim))
              .Append(new string(' ', padding - left))
              .Append(' ').Append(PaintFrame(_theme.BoxVertical));
        }

        return sb.ToString();
    }

    /// <summary>Draws the rule that separates a table's header from its body.</summary>
    private string TableRule(int[] widths)
    {
        var sb = new StringBuilder();
        var h = _theme.BoxHorizontal;

        sb.Append(_theme.BoxVertical);

        for (var i = 0; i < widths.Length; i++)
        {
            sb.Append(new string(h[0], widths[i] + 2));
            sb.Append(i == widths.Length - 1 ? _theme.BoxVertical : _theme.BoxCross);
        }

        return sb.ToString();
    }

    private static int[] ParseAlignments(string line)
    {
        var cells = ParseTableRow(line);
        var alignments = new int[cells.Count];

        for (var i = 0; i < cells.Count; i++)
        {
            var cell = cells[i].Trim();
            var left = cell.StartsWith(':');
            var right = cell.EndsWith(':');

            alignments[i] = left && right ? 1 : right ? 2 : 0;
        }

        return alignments;
    }

    private static List<string> ParseTableRow(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.StartsWith('|'))
            trimmed = trimmed[1..];
        if (trimmed.EndsWith('|'))
            trimmed = trimmed[..^1];

        return trimmed.Split('|').Select(c => c.Trim()).ToList();
    }

    /// <summary>
    /// Parses one table cell. Without ANSI the source markup is kept verbatim - the same rule
    /// the body text follows - so a redirected log still shows what the model wrote.
    /// </summary>
    private List<InlineRun> ParseCell(string cell) => _ansi
        ? InlineMarkdown.Parse(cell)
        : new List<InlineRun> { new(cell, InlineStyle.None) };

    private static bool IsTableSeparator(string line)
    {
        var cells = ParseTableRow(line);
        return cells.Count > 0 && cells.All(c => c.Length > 0 && c.All(ch => ch is '-' or ':' or ' '));
    }

    // -------------------------------------------------------------- text output

    private string PaintPrefix(string prefix, string? glyphStyle)
    {
        if (string.IsNullOrEmpty(prefix))
            return prefix;

        if (glyphStyle is not null)
            return Ansi.Wrap(prefix, _dim ? "2;" + glyphStyle : glyphStyle);

        return Style(prefix, Ansi.Dim);
    }

    private static bool IsFenceStart(string trimmed, out string marker, out string language)
    {
        marker = string.Empty;
        language = string.Empty;

        var copy = trimmed.TrimStart();
        if (!copy.StartsWith("```") && !copy.StartsWith("~~~"))
            return false;

        // A run of backticks longer than three is still one fence.
        var run = 0;
        while (run < copy.Length && copy[run] == copy[0])
            run++;

        marker = copy[..run];
        language = copy[run..].Trim().Split(' ', '\t').FirstOrDefault() ?? string.Empty;
        return true;
    }

    private static bool IsFenceClose(string trimmed, string fenceMarker)
    {
        var copy = trimmed.TrimStart();
        if (!copy.StartsWith(fenceMarker, StringComparison.Ordinal))
            return false;

        var rest = copy[fenceMarker.Length..].Trim();
        return rest.Length == 0;
    }

    /// <summary>
    /// Paints a frame glyph (a code box border, a table rule, the language label).
    ///
    /// Frames are deliberately left at the terminal's default foreground: a box drawn partly
    /// in grey and partly in the default colour reads as a broken frame, since only two of its
    /// four sides take the colour. In the dimmed reasoning stream the frame is dimmed too, so
    /// the whole block stays equally muted.
    /// </summary>
    private string PaintFrame(string text) =>
        _ansi && _dim ? Ansi.Dim(text) : text;

    private string Style(string text, Func<string, string> style) =>
        _ansi ? style(text) : text;

    [GeneratedRegex(@"^\s*(#{1,6})\s+(.+)$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"\s+#+\s*$")]
    private static partial Regex ClosingHashesRegex();

    [GeneratedRegex(@"^\s*([-*_])\s*\1\s*\1[\s\-*_]*$")]
    private static partial Regex HorizontalRuleRegex();

    [GeneratedRegex(@"^\s*((?:>\s?)+)\s?(.*)$")]
    private static partial Regex QuoteRegex();

    [GeneratedRegex(@"^(\s*)[-*+]\s+\[([ xX])\]\s+(.+)$")]
    private static partial Regex TaskRegex();

    [GeneratedRegex(@"^(\s*)([-*+])\s+(.+)$")]
    private static partial Regex BulletRegex();

    [GeneratedRegex(@"^(\s*)(\d+)[.)]\s+(.+)$")]
    private static partial Regex OrderedListRegex();
}
