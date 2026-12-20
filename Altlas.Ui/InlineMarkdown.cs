using System.Text;
using System.Text.RegularExpressions;

namespace Altlas.Ui;

/// <summary>Inline emphasis carried by a run of text.</summary>
[Flags]
internal enum InlineStyle
{
    None = 0,
    Bold = 1,
    Italic = 2,
    Strike = 4,
    Code = 8,
    Url = 16,

    /// <summary>Block quote text: rendered dim so the quote reads as an aside.</summary>
    Muted = 32,

    /// <summary>Deep heading accent (blue).</summary>
    Accent = 64,
}

/// <summary>A stretch of text that shares one inline style.</summary>
internal readonly record struct InlineRun(string Text, InlineStyle Style);

/// <summary>
/// Parses the inline Markdown of one line (code spans, bold, italic, strikethrough and links)
/// into styled runs, and wraps those runs to a terminal width.
///
/// Wrapping works on the runs rather than on the raw line so the markup characters never
/// end up counting toward the line width and a pair of asterisks is never split across two
/// lines - the emphasis is applied first, then the visible text is measured in cells.
/// </summary>
internal static partial class InlineMarkdown
{
    /// <summary>Splits <paramref name="text"/> into styled runs.</summary>
    public static List<InlineRun> Parse(string text, InlineStyle baseStyle = InlineStyle.None)
    {
        var runs = new List<InlineRun>();
        if (string.IsNullOrEmpty(text))
            return runs;

        var cursor = 0;

        foreach (Match match in InlineRegex().Matches(text))
        {
            if (match.Index > cursor)
                runs.Add(new InlineRun(text[cursor..match.Index], baseStyle));

            if (match.Groups["code"].Success)
            {
                // The backticks stay in the output: the cyan colour is the only difference
                // from the source, which keeps code readable in a log or piped file.
                runs.Add(new InlineRun(match.Value, baseStyle | InlineStyle.Code));
            }
            else if (match.Groups["bi"].Success)
            {
                runs.AddRange(Parse(match.Groups["bi"].Value,
                    baseStyle | InlineStyle.Bold | InlineStyle.Italic));
            }
            else if (match.Groups["b"].Success || match.Groups["b2"].Success)
            {
                var inner = match.Groups["b"].Success ? match.Groups["b"].Value : match.Groups["b2"].Value;
                runs.AddRange(Parse(inner, baseStyle | InlineStyle.Bold));
            }
            else if (match.Groups["s"].Success)
            {
                runs.AddRange(Parse(match.Groups["s"].Value, baseStyle | InlineStyle.Strike));
            }
            else if (match.Groups["ltext"].Success)
            {
                runs.AddRange(Parse(match.Groups["ltext"].Value, baseStyle));
                runs.Add(new InlineRun($"({match.Groups["lurl"].Value})", baseStyle | InlineStyle.Url));
            }
            else if (match.Groups["i"].Success || match.Groups["i2"].Success)
            {
                var inner = match.Groups["i"].Success ? match.Groups["i"].Value : match.Groups["i2"].Value;
                runs.AddRange(Parse(inner, baseStyle | InlineStyle.Italic));
            }

            cursor = match.Index + match.Length;
        }

        if (cursor < text.Length)
            runs.Add(new InlineRun(text[cursor..], baseStyle));

        return runs;
    }

    /// <summary>Visible width of a set of runs, in terminal cells.</summary>
    public static int PlainWidth(IReadOnlyList<InlineRun> runs)
    {
        var width = 0;
        foreach (var run in runs)
            width += DisplayWidth.Of(run.Text);

        return width;
    }

    /// <summary>
    /// Wraps runs to <paramref name="firstWidth"/> cells on the first line and
    /// <paramref name="width"/> on the rest.
    /// </summary>
    public static List<List<InlineRun>> Wrap(IReadOnlyList<InlineRun> runs, int firstWidth, int width)
    {
        var text = new StringBuilder();
        foreach (var run in runs)
            text.Append(run.Text);

        var source = text.ToString();
        var styles = new InlineStyle[source.Length];
        var position = 0;

        foreach (var run in runs)
        {
            for (var i = 0; i < run.Text.Length; i++)
                styles[position++] = run.Style;
        }

        var lines = new List<List<InlineRun>>();

        foreach (var segment in TextWrap.Segments(source, firstWidth, width))
        {
            var line = new List<InlineRun>();
            var index = segment.Start;
            var end = segment.Start + segment.Length;

            while (index < end)
            {
                var style = styles[index];
                var stop = index + 1;
                while (stop < end && styles[stop] == style)
                    stop++;

                line.Add(new InlineRun(source[index..stop], style));
                index = stop;
            }

            lines.Add(line);
        }

        return lines;
    }

    /// <summary>
    /// Clips runs to <paramref name="max"/> terminal cells, appending the ellipsis when
    /// something was dropped. Used for table cells, where a single over-long value must not
    /// push every following column out of alignment.
    /// </summary>
    public static List<InlineRun> Truncate(
        IReadOnlyList<InlineRun> runs, int max, string ellipsis)
    {
        if (max <= 0)
            return new List<InlineRun>();

        if (PlainWidth(runs) <= max)
            return runs.ToList();

        var suffix = DisplayWidth.Of(ellipsis) <= max ? ellipsis : string.Empty;
        var budget = max - DisplayWidth.Of(suffix);
        var result = new List<InlineRun>();
        var used = 0;

        foreach (var run in runs)
        {
            if (used >= budget)
                break;

            var kept = new StringBuilder();
            foreach (var rune in run.Text.EnumerateRunes())
            {
                var width = DisplayWidth.Of(rune);
                if (used + width > budget)
                    break;

                kept.Append(rune.ToString());
                used += width;
            }

            if (kept.Length > 0)
                result.Add(run with { Text = kept.ToString() });
        }

        if (suffix.Length > 0)
            result.Add(new InlineRun(suffix, InlineStyle.None));

        return result;
    }

    /// <summary>Renders runs to text, optionally wrapped in SGR sequences.</summary>
    public static string Render(IReadOnlyList<InlineRun> runs, bool ansi, bool dim)
    {
        var sb = new StringBuilder();

        if (!ansi)
        {
            foreach (var run in runs)
                sb.Append(run.Text);

            return sb.ToString();
        }

        foreach (var run in runs)
        {
            var codes = Codes(run.Style, dim);
            sb.Append(codes.Length == 0 ? run.Text : Ansi.Wrap(run.Text, codes));
        }

        return sb.ToString();
    }

    private static string[] Codes(InlineStyle style, bool dim)
    {
        var codes = new List<string>(6);

        if (dim || style.HasFlag(InlineStyle.Muted))
            codes.Add("2");
        if (style.HasFlag(InlineStyle.Bold))
            codes.Add("1");
        if (style.HasFlag(InlineStyle.Italic))
            codes.Add("3");
        if (style.HasFlag(InlineStyle.Strike))
            codes.Add("9");
        if (style.HasFlag(InlineStyle.Code))
            codes.Add("36");
        if (style.HasFlag(InlineStyle.Url))
            codes.Add("90");
        if (style.HasFlag(InlineStyle.Accent))
            codes.Add("34");

        return codes.ToArray();
    }

    [GeneratedRegex(
        "`(?<code>[^`\\n]+)`" +
        "|\\*\\*\\*(?<bi>[^*\\n]+?)\\*\\*\\*" +
        "|\\*\\*(?<b>[^*\\n]+?)\\*\\*|__(?<b2>[^_\\n]+?)__" +
        "|~~(?<s>[^~\\n]+?)~~" +
        "|\\[(?<ltext>[^\\]\\n]+)\\]\\((?<lurl>[^)\\s]+)\\)" +
        "|(?<![\\w*])\\*(?<i>[^*\\n]+?)\\*(?![\\w*])" +
        "|(?<![\\w_])_(?<i2>[^_\\n]+?)_(?![\\w_])")]
    private static partial Regex InlineRegex();
}
