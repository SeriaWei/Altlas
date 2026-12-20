using System.Text;
using System.Text.RegularExpressions;

namespace Altlas.Ui;

/// <summary>
/// Incremental Markdown renderer for streamed assistant output.
///
/// Complete lines are styled as soon as they arrive (headings, lists, quotes, task lists,
/// inline bold/italic/code/links, fenced code blocks); tables are buffered until the block
/// ends so column widths can be aligned against their widest cell. Anything unrecognised is
/// passed through unchanged, so malformed model output can never break rendering.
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

    /// <summary>
    /// When true, an unterminated line is drawn as a provisional one-row preview instead
    /// of being held back. Used for reasoning: it streams token by token with few newlines,
    /// so line-only rendering would make it appear in bursts.
    /// </summary>
    private readonly bool _live;

    private bool _previewVisible;

    private readonly StringBuilder _pending = new();
    private readonly List<string> _table = new();
    private int[]? _tableAlignments;
    private bool _tableHasHeader;

    private bool _inFence;
    private string _fenceMarker = string.Empty;
    private string _fenceLanguage = string.Empty;
    private int _fenceLineNumber;
    private int _fenceWidth;

    private bool _lastLineWasBlank;

    /// <param name="output">Destination for rendered text.</param>
    /// <param name="theme">Glyph set for the active console.</param>
    /// <param name="ansi">True when SGR escape sequences may be emitted.</param>
    /// <param name="width">Usable console width in cells; 0 or less disables wrapping.</param>
    /// <param name="dim">Renders the whole stream dim (used for the reasoning block).</param>
    /// <param name="live">
    /// Draws an unterminated line as a provisional preview as it arrives. Requires ANSI so
    /// the preview can be erased when the line completes or grows.
    /// </param>
    public MarkdownStreamRenderer(
        TextWriter output,
        Theme theme,
        bool ansi,
        int width = DefaultWidth,
        bool dim = false,
        bool live = false)
    {
        _out = output;
        _theme = theme;
        _ansi = ansi;
        _dim = dim;
        _live = live && ansi;
        _width = width <= 0 ? 0 : Math.Max(MinWidth, width);
    }

    /// <summary>Feeds a chunk of Markdown text; complete lines are emitted immediately.</summary>
    public void Write(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
            return;

        _pending.Append(chunk);

        var text = _pending.ToString();
        var lastNewline = text.LastIndexOf('\n');
        if (lastNewline < 0)
        {
            DrawPreview();
            return;
        }

        ClearPreview();

        var complete = text[..lastNewline];
        _pending.Clear();
        _pending.Append(text[(lastNewline + 1)..]);

        foreach (var raw in SplitLines(complete))
            RenderLine(raw);

        DrawPreview();
    }

    /// <summary>Emits whatever is still buffered (partial line, pending table, open fence).</summary>
    public void Flush()
    {
        ClearPreview();

        if (_pending.Length > 0)
        {
            var line = _pending.ToString();
            _pending.Clear();

            // The buffer holds an unterminated line; render it as one. A pending table row
            // lands back in the table buffer here, which is why the table is flushed after.
            RenderLine(line);
        }

        FlushTable();

        if (_inFence)
            CloseFence();

        // A finished block must not carry its blank-line memory into the next one: the next
        // stream starts on whatever the renderer left behind, not on this one's last line.
        _lastLineWasBlank = false;

        _out.Flush();
    }

    /// <summary>
    /// Draws the buffered unterminated line as a single-row preview. It is capped to the
    /// console width so the next redraw can always erase it with one carriage return.
    /// </summary>
    private void DrawPreview()
    {
        if (!_live || _pending.Length == 0 || _inFence || _table.Count > 0)
            return;

        var text = _pending.ToString().TrimEnd('\r');
        if (text.Length == 0)
            return;

        if (_width > 0)
        {
            // Leave one cell free so an exactly-full preview cannot wrap the terminal and
            // turn the next carriage return into a second row.
            var budget = Math.Max(1, _width - 1);
            if (DisplayWidth.Of(text) > budget)
                text = "…" + Tail(text, Math.Max(0, budget - 1));
        }

        _out.Write('\r');
        _out.Write(Ansi.ClearToEndOfLine);
        _out.Write(_dim ? Ansi.Dim(text) : text);
        _out.Flush();
        _previewVisible = true;
    }

    /// <summary>
    /// Last <paramref name="maxCells"/> columns of <paramref name="text"/>. A long
    /// unterminated reasoning line keeps moving instead of freezing on its first lineful.
    /// </summary>
    private static string Tail(string text, int maxCells)
    {
        if (maxCells <= 0)
            return string.Empty;

        var runes = text.EnumerateRunes().ToList();
        var used = 0;
        var start = runes.Count;

        for (var i = runes.Count - 1; i >= 0; i--)
        {
            var width = DisplayWidth.Of(runes[i]);
            if (used + width > maxCells)
                break;

            used += width;
            start = i;
        }

        if (start == 0)
            return text;

        var builder = new System.Text.StringBuilder();
        for (var i = start; i < runes.Count; i++)
            builder.Append(runes[i].ToString());

        return builder.ToString();
    }

    /// <summary>Erases a provisional preview so the completed line can be rendered in its place.</summary>
    private void ClearPreview()
    {
        if (!_previewVisible)
            return;

        _out.Write('\r');
        _out.Write(Ansi.ClearToEndOfLine);
        _out.Flush();
        _previewVisible = false;
    }

    private static IEnumerable<string> SplitLines(string text)
    {
        // Treat \r\n as a single separator so streamed CRLF output does not
        // leave stray carriage returns in the middle of the screen. A \r left dangling by a
        // chunk boundary (the \r\n split across two chunks) is dropped by RenderLine.
        var normalized = text.Replace("\r\n", "\n");
        return normalized.Split('\n');
    }

    private void RenderLine(string line)
    {
        var trimmed = line.TrimEnd('\r');

        if (_inFence)
        {
            if (IsFenceClose(trimmed))
                CloseFence();
            else
                RenderCodeLine(trimmed);

            return;
        }

        // A table that just ended: render it before handling the new line.
        if (_table.Count > 0 && !trimmed.StartsWith('|'))
            FlushTable();

        if (IsFenceStart(trimmed, out var openMarker, out var language))
        {
            OpenFence(openMarker, language);
            return;
        }

        if (trimmed.Length == 0)
        {
            if (!_lastLineWasBlank)
                _out.WriteLine();

            _lastLineWasBlank = true;
            return;
        }

        _lastLineWasBlank = false;

        if (trimmed.StartsWith('|'))
        {
            AddTableLine(trimmed);
            return;
        }

        // Every other line is emitted the moment it arrives: a paragraph line is only known
        // to be one of several once the next line shows up, and holding it back would defeat
        // the point of streaming.
        var block = Classify(trimmed)
                    ?? new LineBlock(string.Empty, string.Empty, trimmed, InlineStyle.None, null, false,
                        BlockKind.Text);

        RenderBlock(block);
    }

    /// <summary>
    /// Writes one block: its indent, its marker, then the inline Markdown wrapped to the
    /// console width. A wrapped quote keeps repeating its marker; a list item gets a hanging
    /// indent instead, so a continuation reads as part of the same item rather than as a new
    /// bullet.
    /// </summary>
    private void RenderBlock(LineBlock block)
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
                _out.WriteLine((i == 0 ? indent + marker : continuation) + plain[i]);

            return;
        }

        var runs = InlineMarkdown.Parse(block.Body, block.Style);

        if (block.Kind == BlockKind.Heading)
            runs = runs.Select(run => run with { Style = run.Style | InlineStyle.Bold }).ToList();

        var lines = available <= 0
            ? new List<List<InlineRun>> { runs }
            : InlineMarkdown.Wrap(runs, available, available);

        for (var i = 0; i < lines.Count; i++)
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

            sb.Append(InlineMarkdown.Render(lines[i], _ansi, _dim));
            _out.WriteLine(sb.ToString());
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

    /// <summary>
    /// Opens a code block. Without a known console width the box cannot be laid out at all - a
    /// long line would stick out past the right border - so the code falls back to plain muted
    /// text with the language label on its own line.
    /// </summary>
    private void OpenFence(string marker, string language)
    {
        _inFence = true;
        _fenceMarker = marker;
        _fenceLanguage = language;
        _fenceLineNumber = 0;
        _fenceWidth = _width;

        if (_width <= 0)
        {
            _out.WriteLine(PaintFrame($"``` {language}".TrimEnd()));
            return;
        }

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

        _out.WriteLine(PaintFrame(line.ToString()));
    }

    private void CloseFence()
    {
        if (!_inFence)
            return;

        _inFence = false;
        _fenceLanguage = string.Empty;
        _lastLineWasBlank = false;

        // The width-less fallback opened with a plain fence; close it with the same marker so
        // the block still reads as one unit in a log.
        if (_fenceWidth <= 0)
        {
            _out.WriteLine(PaintFrame(_fenceMarker));
            _fenceMarker = string.Empty;
            return;
        }

        var bottom = _theme.BoxBottomLeft
                     + new string(_theme.BoxHorizontal[0], Math.Max(1, _fenceWidth - 2))
                     + _theme.BoxBottomRight;

        _out.WriteLine(PaintFrame(bottom));
        _fenceMarker = string.Empty;
    }

    private void RenderCodeLine(string line)
    {
        var content = line.TrimEnd();
        _fenceLineNumber++;

        if (_fenceWidth <= 0)
        {
            _out.WriteLine(Style(content, Ansi.Dim));
            _lastLineWasBlank = false;
            return;
        }

        // Past the gutter's budget the number simply widens - clipping it would make two
        // different lines look identical - and the text column shrinks to match, so the right
        // border still lands in one column for every row of this line.
        var gutter = _fenceLineNumber.ToString().PadLeft(GutterDigits);
        var inner = Math.Max(10, _fenceWidth - CodePaddingWidth - Math.Max(0, gutter.Length - GutterDigits));
        var colors = SyntaxHighlighter.BuildColors(content, _fenceLanguage);

        var segments = content.Length == 0
            ? new List<TextRange> { new(0, 0) }
            : TextWrap.Segments(content, inner, inner);

        var blank = new string(' ', gutter.Length);

        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            var text = segment.Slice(content);
            var cells = DisplayWidth.Of(text);

            // The padding exists to keep the right border in the same column on every row;
            // a segment that already overflows simply gets none.
            var padding = new string(' ', Math.Max(0, inner - cells));

            // Continuation lines of a wrapped code line keep the gutter blank so the numbers
            // still point at the first physical line.
            var numbers = i == 0 ? gutter : blank;

            var sb = new StringBuilder();
            sb.Append(PaintFrame(_theme.BoxVertical))
                .Append(' ')
                .Append(numbers)
                .Append("  ")
                .Append(StyledCode(content, segment, colors))
                .Append(padding)
                .Append(' ')
                .Append(PaintFrame(_theme.BoxVertical));

            _out.WriteLine(sb.ToString());
        }

        _lastLineWasBlank = false;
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

    private void AddTableLine(string line)
    {
        if (IsTableSeparator(line))
        {
            // The separator row only carries alignment (and marks the first row as the
            // header); it is never drawn.
            _tableAlignments = ParseAlignments(line);
            _tableHasHeader = _table.Count > 0;
            return;
        }

        _table.Add(line);
    }

    private void FlushTable()
    {
        if (_table.Count == 0)
        {
            _tableAlignments = null;
            _tableHasHeader = false;
            return;
        }

        var rows = _table.Select(r => ParseTableRow(r).Select(ParseCell).ToList()).ToList();
        var alignments = _tableAlignments;
        var hasHeader = _tableHasHeader;

        _table.Clear();
        _tableAlignments = null;
        _tableHasHeader = false;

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
            _out.WriteLine(RenderTableRow(rows[r], widths, alignments, isHeader));

            if (isHeader)
                _out.WriteLine(PaintFrame(TableRule(widths)));
        }

        _lastLineWasBlank = false;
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

    private bool IsFenceClose(string trimmed)
    {
        var copy = trimmed.TrimStart();
        if (!copy.StartsWith(_fenceMarker, StringComparison.Ordinal))
            return false;

        var rest = copy[_fenceMarker.Length..].Trim();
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
