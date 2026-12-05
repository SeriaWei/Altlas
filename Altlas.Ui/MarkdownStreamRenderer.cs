using System.Text;
using System.Text.RegularExpressions;

namespace Altlas.Ui;

/// <summary>
/// Incremental Markdown renderer for streamed assistant output.
///
/// Complete lines are styled as soon as they arrive (headings, bullets, quotes, inline
/// bold/italic/code, fenced code blocks); tables are buffered until the block ends so
/// column widths can be aligned. Anything unrecognised is passed through unchanged, so
/// malformed model output can never break rendering.
/// </summary>
public sealed partial class MarkdownStreamRenderer
{
    private readonly TextWriter _out;
    private readonly Theme _theme;
    private readonly bool _ansi;

    private readonly StringBuilder _pending = new();
    private readonly List<string> _table = new();
    private bool _inFence;
    private string _fenceMarker = string.Empty;
    private bool _lastLineWasBlank;

    public MarkdownStreamRenderer(TextWriter output, Theme theme, bool ansi)
    {
        _out = output;
        _theme = theme;
        _ansi = ansi;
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
            return;

        var complete = text[..lastNewline];
        _pending.Clear();
        _pending.Append(text[(lastNewline + 1)..]);

        foreach (var raw in SplitLines(complete))
            RenderLine(raw);
    }

    /// <summary>Emits whatever is still buffered (partial line plus a pending table).</summary>
    public void Flush()
    {
        FlushTable();

        if (_pending.Length > 0)
        {
            var line = _pending.ToString();
            _pending.Clear();
            RenderLine(line);
            _out.WriteLine();
        }

        if (_inFence)
        {
            _inFence = false;
            _out.WriteLine(Style(_fenceMarker, static s => s));
        }

        _out.Flush();
    }

    private static IEnumerable<string> SplitLines(string text)
    {
        // Treat \r\n as a single separator so streamed CRLF output does not
        // leave stray carriage returns in the middle of the screen.
        var normalized = text.Replace("\r\n", "\n");
        return normalized.Split('\n');
    }

    private void RenderLine(string line)
    {
        var trimmed = line.TrimEnd('\r');

        // A table that just ended: render it before handling the new line.
        if (_table.Count > 0 && !trimmed.StartsWith('|'))
            FlushTable();

        if (_inFence)
        {
            if (IsFenceStart(trimmed, out var marker) && marker == _fenceMarker)
            {
                _inFence = false;
                _out.WriteLine(Style(marker, static s => s));
            }
            else
            {
                _out.WriteLine(Style(trimmed, Ansi.Dim));
            }

            _lastLineWasBlank = false;
            return;
        }

        if (IsFenceStart(trimmed, out var openMarker))
        {
            _inFence = true;
            _fenceMarker = openMarker;

            // Anything after the fence marker is the language hint.
            var language = trimmed.TrimStart()[openMarker.Length..].Trim();
            _out.WriteLine(Style(string.IsNullOrEmpty(language) ? openMarker : $"{openMarker} {language}", Ansi.Dim));
            _lastLineWasBlank = false;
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
            if (!IsTableSeparator(trimmed))
                _table.Add(trimmed);
            return;
        }

        if (HeadingRegex().Match(trimmed) is { Success: true } heading)
        {
            var level = heading.Groups[1].Value.Length;
            var body = heading.Groups[2].Value;
            var marker = HeadingMarker(level);
            var title = marker.Length == 0 ? body : $"{marker} {body}";
            _out.WriteLine(_ansi ? (level <= 2 ? Ansi.Bold(title) : Ansi.BoldBlue(title)) : title);
            return;
        }

        if (HorizontalRuleRegex().IsMatch(trimmed))
        {
            _out.WriteLine(Style(new string(_theme.Horizontal, 40), Ansi.Dim));
            return;
        }

        if (QuoteRegex().Match(trimmed) is { Success: true } quote)
        {
            var body = StyleInline(quote.Groups[2].Value, _ansi);
            _out.WriteLine(Ansi.Dim(_theme.Separator + body));
            return;
        }

        if (BulletRegex().Match(trimmed) is { Success: true } bullet)
        {
            var indent = bullet.Groups[1].Value;
            var body = StyleInline(bullet.Groups[3].Value, _ansi);
            _out.Write(indent);
            _out.Write(Style(_theme.Bullet.TrimEnd(), _ansi ? Ansi.Cyan : static s => s));
            _out.Write(' ');
            _out.WriteLine(body);
            return;
        }

        if (OrderedListRegex().Match(trimmed) is { Success: true } ordered)
        {
            var indent = ordered.Groups[1].Value;
            var number = ordered.Groups[2].Value;
            var body = StyleInline(ordered.Groups[3].Value, _ansi);
            _out.Write(indent);
            _out.Write(Style(number + ".", _ansi ? Ansi.Cyan : static s => s));
            _out.Write(' ');
            _out.WriteLine(body);
            return;
        }

        _out.WriteLine(StyleInline(trimmed, _ansi));
    }

    private void FlushTable()
    {
        if (_table.Count == 0)
            return;

        var rows = _table.Select(ParseTableRow).ToList();
        _table.Clear();

        var columns = rows.Max(r => r.Count);
        if (columns == 0)
            return;

        var widths = new int[columns];
        foreach (var row in rows)
            for (var i = 0; i < row.Count; i++)
                widths[i] = Math.Max(widths[i], DisplayWidth(row[i]));

        foreach (var row in rows)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < columns; i++)
            {
                var cell = i < row.Count ? row[i] : string.Empty;
                var padding = new string(' ', Math.Max(0, widths[i] - DisplayWidth(cell)));
                sb.Append(' ').Append(cell).Append(padding).Append(' ');
                if (i < columns - 1)
                    sb.Append(_theme.Unicode ? "│" : "|");
            }

            _out.WriteLine(_ansi ? Ansi.Gray(sb.ToString()) : sb.ToString());
        }
    }

    private static IReadOnlyList<string> ParseTableRow(string line)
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

    private static int DisplayWidth(string text) => text.Length;

    private string HeadingMarker(int level) =>
        _theme.Unicode
            ? (level <= 2 ? "\u25a0" : "\u25aa")
            : string.Empty;

    private static bool IsFenceStart(string trimmed, out string marker)
    {
        marker = string.Empty;
        var trimmedCopy = trimmed.TrimStart();
        if (!trimmedCopy.StartsWith("```") && !trimmedCopy.StartsWith("~~~"))
            return false;

        marker = trimmedCopy[..3];
        return true;
    }

    private static string StyleInline(string text, bool ansi)
    {
        if (!ansi)
            return text;

        return InlineRegex().Replace(text, match =>
        {
            if (match.Groups["code"].Success)
                return Ansi.Cyan("`" + match.Groups["code"].Value + "`");

            if (match.Groups["bold"].Success)
                return Ansi.Bold(match.Groups["bold"].Value);

            if (match.Groups["strike"].Success)
                return Ansi.Strikethrough(match.Groups["strike"].Value);

            if (match.Groups["link"].Success)
            {
                var url = match.Groups["url"].Value;
                return $"{match.Groups["text"].Value}{Ansi.Gray("(" + url + ")")}";
            }

            if (match.Groups["italic"].Success)
                return Ansi.Italic(match.Groups["italic"].Value);

            return match.Value;
        });
    }

    private string Style(string text, Func<string, string> style) =>
        _ansi ? style(text) : text;

    [GeneratedRegex(@"^(#{1,6})\s+(.+)$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^\s*([-*_])\s*\1\s*\1[\s\-*_]*$")]
    private static partial Regex HorizontalRuleRegex();

    [GeneratedRegex(@"^\s*>\s?(.*)$")]
    private static partial Regex QuoteRegex();

    [GeneratedRegex(@"^(\s*)([-*+])\s+(.+)$")]
    private static partial Regex BulletRegex();

    [GeneratedRegex(@"^(\s*)(\d+)[.)]\s+(.+)$")]
    private static partial Regex OrderedListRegex();

    [GeneratedRegex(@"`(?<code>[^`\n]+)`|\*\*(?<bold>[^*\n]+)\*\*|~~(?<strike>[^~\n]+)~~|\[(?<text>[^\]\n]+)\]\((?<url>[^)\s]+)\)|(?<![\w*])\*(?<italic>[^*\n]+)\*(?![\w*])")]
    private static partial Regex InlineRegex();
}