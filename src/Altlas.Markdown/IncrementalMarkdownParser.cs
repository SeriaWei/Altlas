using System.Text;
using System.Text.RegularExpressions;

namespace Altlas.Markdown;

/// <summary>
/// Splits streamed Markdown into top-level blocks incrementally.
///
/// Complete lines are folded into blocks as soon as their newline arrives; a block that needs
/// lookahead (paragraph until a blank line or new block start, a fence until its closing
/// marker, a table until a non-row line) stays open and is reported through
/// <see cref="Preview"/> together with the unterminated trailing line. Consumers render
/// completed blocks once and re-render only the open tail, so the stream is visible token by
/// token without re-parsing the whole document.
///
/// The splitter is deliberately conservative: it mirrors the line shapes the console
/// renderer understands (headings, rules, quotes, list items, fenced code, pipe tables,
/// paragraphs). Anything it does not recognise stays in a paragraph and is still shown.
/// </summary>
public sealed partial class IncrementalMarkdownParser
{
    private readonly StringBuilder _pending = new();
    private readonly List<string> _openLines = new();
    private readonly List<string> _tableRawLines = new();

    private MarkdownBlockKind? _openKind;
    private string _fenceMarker = string.Empty;
    private string _fenceLanguage = string.Empty;
    private int[]? _tableAlignments;
    private bool _tableHasHeader;

    /// <summary>
    /// The block currently being streamed, including any unterminated trailing line. Null
    /// when nothing is open and no non-whitespace partial line is buffered.
    /// </summary>
    public MarkdownBlock? Preview => BuildPreview();

    /// <summary>Feeds a chunk and returns block lifecycle events for lines it completed.</summary>
    public IReadOnlyList<MarkdownBlockEvent> Write(string chunk)
    {
        var events = new List<MarkdownBlockEvent>();
        if (string.IsNullOrEmpty(chunk))
            return events;

        foreach (var c in chunk)
        {
            if (c == '\n')
            {
                var line = _pending.ToString();
                _pending.Clear();
                ProcessLine(line, events);
            }
            else
            {
                _pending.Append(c);
            }
        }

        return events;
    }

    /// <summary>
    /// Ends the stream: treats the buffered partial line as complete, then closes any open
    /// block so nothing stays buffered.
    /// </summary>
    public IReadOnlyList<MarkdownBlockEvent> Flush()
    {
        var events = new List<MarkdownBlockEvent>();

        if (_pending.Length > 0)
        {
            var line = _pending.ToString();
            _pending.Clear();
            ProcessLine(line, events);
        }

        if (_openKind is not null)
            CompleteOpen(events);

        return events;
    }

    private void ProcessLine(string rawLine, List<MarkdownBlockEvent> events)
    {
        var line = rawLine.TrimEnd('\r');

        if (_openKind == MarkdownBlockKind.CodeFence)
        {
            if (IsFenceClose(line, _fenceMarker))
                CompleteOpen(events);
            else
            {
                _openLines.Add(line);
                EmitUpdated(events);
            }

            return;
        }

        if (_openKind == MarkdownBlockKind.Table)
        {
            if (line.StartsWith('|'))
            {
                AddTableLine(line);
                EmitUpdated(events);
                return;
            }

            CompleteOpen(events);
            // Fall through: the line that ended the table starts the next block.
        }

        if (_openKind == MarkdownBlockKind.Paragraph)
        {
            if (line.Length == 0 || IsBlockStart(line))
            {
                CompleteOpen(events);

                if (line.Length == 0)
                {
                    EmitBlank(events);
                    return;
                }
            }
            else
            {
                _openLines.Add(line);
                EmitUpdated(events);
                return;
            }
        }

        if (line.Length == 0)
        {
            EmitBlank(events);
            return;
        }

        if (IsFenceStart(line, out var marker, out var language))
        {
            _openKind = MarkdownBlockKind.CodeFence;
            _openLines.Clear();
            _fenceMarker = marker;
            _fenceLanguage = language;
            EmitStarted(events);
            return;
        }

        if (line.StartsWith('|'))
        {
            _openKind = MarkdownBlockKind.Table;
            _openLines.Clear();
            _tableRawLines.Clear();
            _tableAlignments = null;
            _tableHasHeader = false;
            AddTableLine(line);
            EmitStarted(events);
            return;
        }

        var shape = Classify(line);
        if (shape.Kind != MarkdownBlockKind.Paragraph)
        {
            events.Add(new MarkdownBlockEvent(
                MarkdownEventKind.Completed, BuildSingleLineBlock(line, shape)));
            return;
        }

        _openKind = MarkdownBlockKind.Paragraph;
        _openLines.Clear();
        _openLines.Add(line);
        EmitStarted(events);
    }

    private void AddTableLine(string line)
    {
        _tableRawLines.Add(line);

        if (IsTableSeparator(line))
        {
            _tableAlignments = ParseAlignments(line);
            _tableHasHeader = _openLines.Count > 0;
        }
        else
        {
            _openLines.Add(line);
        }
    }

    private void EmitStarted(List<MarkdownBlockEvent> events) =>
        events.Add(new MarkdownBlockEvent(MarkdownEventKind.Started, BuildOpenSnapshot()));

    private void EmitUpdated(List<MarkdownBlockEvent> events) =>
        events.Add(new MarkdownBlockEvent(MarkdownEventKind.Updated, BuildOpenSnapshot()));

    private static void EmitBlank(List<MarkdownBlockEvent> events) =>
        events.Add(new MarkdownBlockEvent(
            MarkdownEventKind.Completed,
            new MarkdownBlock(MarkdownBlockKind.Blank, [string.Empty], string.Empty, IsClosed: true)));

    private MarkdownBlock BuildOpenSnapshot()
    {
        switch (_openKind)
        {
            case MarkdownBlockKind.CodeFence:
            {
                var raw = new StringBuilder();
                raw.Append(_fenceMarker).Append(_fenceLanguage);
                foreach (var line in _openLines)
                    raw.Append('\n').Append(line);

                return new MarkdownBlock(
                    MarkdownBlockKind.CodeFence,
                    _openLines.ToArray(),
                    raw.ToString(),
                    Language: _fenceLanguage,
                    FenceMarker: _fenceMarker,
                    IsClosed: false);
            }

            case MarkdownBlockKind.Table:
                return new MarkdownBlock(
                    MarkdownBlockKind.Table,
                    _openLines.ToArray(),
                    string.Join('\n', _tableRawLines),
                    HasHeader: _tableHasHeader,
                    Alignments: _tableAlignments,
                    IsClosed: false);

            default:
                return new MarkdownBlock(
                    MarkdownBlockKind.Paragraph,
                    _openLines.ToArray(),
                    string.Join('\n', _openLines),
                    IsClosed: false);
        }
    }

    private void CompleteOpen(List<MarkdownBlockEvent> events)
    {
        if (_openKind is null)
            return;

        var kind = _openKind.Value;
        MarkdownBlock block;

        switch (kind)
        {
            case MarkdownBlockKind.CodeFence:
            {
                var raw = new StringBuilder();
                raw.Append(_fenceMarker).Append(_fenceLanguage);
                foreach (var line in _openLines)
                    raw.Append('\n').Append(line);
                raw.Append('\n').Append(_fenceMarker);

                block = new MarkdownBlock(
                    MarkdownBlockKind.CodeFence,
                    _openLines.ToArray(),
                    raw.ToString(),
                    Language: _fenceLanguage,
                    FenceMarker: _fenceMarker,
                    IsClosed: true);
                break;
            }

            case MarkdownBlockKind.Table:
                block = new MarkdownBlock(
                    MarkdownBlockKind.Table,
                    _openLines.ToArray(),
                    string.Join('\n', _tableRawLines),
                    HasHeader: _tableHasHeader,
                    Alignments: _tableAlignments,
                    IsClosed: true);
                break;

            default:
                block = new MarkdownBlock(
                    MarkdownBlockKind.Paragraph,
                    _openLines.ToArray(),
                    string.Join('\n', _openLines),
                    IsClosed: true);
                break;
        }

        _openKind = null;
        _openLines.Clear();
        _tableRawLines.Clear();
        _tableAlignments = null;
        _tableHasHeader = false;
        _fenceMarker = string.Empty;
        _fenceLanguage = string.Empty;

        events.Add(new MarkdownBlockEvent(MarkdownEventKind.Completed, block));
    }

    private MarkdownBlock? BuildPreview()
    {
        if (_openKind is not null)
        {
            var pendingLine = _pending.Length > 0 ? _pending.ToString().TrimEnd('\r') : null;
            return BuildOpenSnapshotWithPending(pendingLine);
        }

        if (_pending.Length == 0)
            return null;

        var line = _pending.ToString().TrimEnd('\r');
        if (string.IsNullOrWhiteSpace(line))
            return null;

        if (IsFenceStart(line, out var marker, out var language))
        {
            return new MarkdownBlock(
                MarkdownBlockKind.CodeFence,
                Array.Empty<string>(),
                marker + language,
                Language: language,
                FenceMarker: marker,
                IsClosed: false);
        }

        if (line.StartsWith('|'))
        {
            var rows = new List<string>();
            int[]? alignments = null;
            if (IsTableSeparator(line))
                alignments = ParseAlignments(line);
            else
                rows.Add(line);

            return new MarkdownBlock(
                MarkdownBlockKind.Table,
                rows,
                line,
                HasHeader: false,
                Alignments: alignments,
                IsClosed: false);
        }

        var shape = Classify(line);
        return shape.Kind != MarkdownBlockKind.Paragraph
            ? BuildSingleLineBlock(line, shape, closed: false)
            : new MarkdownBlock(
                MarkdownBlockKind.Paragraph,
                [line],
                line,
                IsClosed: false);
    }

    private MarkdownBlock BuildOpenSnapshotWithPending(string? pendingLine)
    {
        switch (_openKind)
        {
            case MarkdownBlockKind.CodeFence:
            {
                var lines = new List<string>(_openLines);
                if (pendingLine is not null)
                    lines.Add(pendingLine);

                var raw = new StringBuilder();
                raw.Append(_fenceMarker).Append(_fenceLanguage);
                foreach (var line in lines)
                    raw.Append('\n').Append(line);

                return new MarkdownBlock(
                    MarkdownBlockKind.CodeFence,
                    lines,
                    raw.ToString(),
                    Language: _fenceLanguage,
                    FenceMarker: _fenceMarker,
                    IsClosed: false);
            }

            case MarkdownBlockKind.Table:
            {
                var rows = new List<string>(_openLines);
                var rawLines = new List<string>(_tableRawLines);
                var alignments = _tableAlignments;
                var hasHeader = _tableHasHeader;

                if (pendingLine is not null && pendingLine.StartsWith('|'))
                {
                    if (IsTableSeparator(pendingLine))
                    {
                        alignments = ParseAlignments(pendingLine);
                        hasHeader = rows.Count > 0;
                        rawLines.Add(pendingLine);
                    }
                    else
                    {
                        rows.Add(pendingLine);
                        rawLines.Add(pendingLine);
                    }
                }

                return new MarkdownBlock(
                    MarkdownBlockKind.Table,
                    rows,
                    string.Join('\n', rawLines),
                    HasHeader: hasHeader,
                    Alignments: alignments,
                    IsClosed: false);
            }

            default:
            {
                var lines = new List<string>(_openLines);
                if (pendingLine is not null)
                    lines.Add(pendingLine);

                return new MarkdownBlock(
                    MarkdownBlockKind.Paragraph,
                    lines,
                    string.Join('\n', lines),
                    IsClosed: false);
            }
        }
    }

    private static MarkdownBlock BuildSingleLineBlock(string line, LineShape shape, bool closed = true)
    {
        var (kind, level) = shape.Kind switch
        {
            MarkdownBlockKind.Heading => (MarkdownBlockKind.Heading, shape.HeadingLevel),
            MarkdownBlockKind.HorizontalRule => (MarkdownBlockKind.HorizontalRule, 0),
            MarkdownBlockKind.Quote => (MarkdownBlockKind.Quote, 0),
            MarkdownBlockKind.ListItem => (MarkdownBlockKind.ListItem, 0),
            _ => (MarkdownBlockKind.Paragraph, 0),
        };

        return new MarkdownBlock(kind, [line], line, HeadingLevel: level, IsClosed: closed);
    }

    private static bool IsBlockStart(string line) =>
        IsFenceStart(line, out _, out _)
        || line.StartsWith('|')
        || Classify(line).Kind != MarkdownBlockKind.Paragraph;

    private static LineShape Classify(string line)
    {
        if (HeadingRegex().Match(line) is { Success: true } heading)
            return new LineShape(MarkdownBlockKind.Heading, heading.Groups[1].Value.Length);

        if (HorizontalRuleRegex().IsMatch(line))
            return new LineShape(MarkdownBlockKind.HorizontalRule, 0);

        if (QuoteRegex().IsMatch(line))
            return new LineShape(MarkdownBlockKind.Quote, 0);

        if (TaskRegex().IsMatch(line) || BulletRegex().IsMatch(line) || OrderedListRegex().IsMatch(line))
            return new LineShape(MarkdownBlockKind.ListItem, 0);

        return new LineShape(MarkdownBlockKind.Paragraph, 0);
    }

    private static bool IsFenceStart(string line, out string marker, out string language)
    {
        marker = string.Empty;
        language = string.Empty;

        var copy = line.TrimStart();
        if (!copy.StartsWith("```") && !copy.StartsWith("~~~"))
            return false;

        var run = 0;
        while (run < copy.Length && copy[run] == copy[0])
            run++;

        marker = copy[..run];
        language = copy[run..].Trim().Split(' ', '\t').FirstOrDefault() ?? string.Empty;
        return true;
    }

    private static bool IsFenceClose(string line, string fenceMarker)
    {
        var copy = line.TrimStart();
        if (!copy.StartsWith(fenceMarker, StringComparison.Ordinal))
            return false;

        return copy[fenceMarker.Length..].Trim().Length == 0;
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

    private static bool IsTableSeparator(string line)
    {
        var cells = ParseTableRow(line);
        return cells.Count > 0 && cells.All(c => c.Length > 0 && c.All(ch => ch is '-' or ':' or ' '));
    }

    private readonly record struct LineShape(MarkdownBlockKind Kind, int HeadingLevel);

    [GeneratedRegex(@"^\s*(#{1,6})\s+(.+)$")]
    private static partial Regex HeadingRegex();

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
