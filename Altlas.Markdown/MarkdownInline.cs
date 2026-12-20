using System.Text.RegularExpressions;

namespace Altlas.Markdown;

/// <summary>Inline emphasis carried by a run of text.</summary>
[Flags]
public enum MarkdownInlineStyle
{
    None = 0,
    Bold = 1,
    Italic = 2,
    Strike = 4,
    Code = 8,
    Url = 16,
}

/// <summary>A stretch of text sharing one inline style.</summary>
public readonly record struct MarkdownInlineRun(string Text, MarkdownInlineStyle Style);

/// <summary>
/// Splits inline Markdown (code spans, bold, italic, strikethrough, links) into styled runs.
/// Shared by renderers that want structured runs rather than raw markup.
/// </summary>
public static partial class MarkdownInline
{
    public static List<MarkdownInlineRun> Parse(string text, MarkdownInlineStyle baseStyle = MarkdownInlineStyle.None)
    {
        var runs = new List<MarkdownInlineRun>();
        if (string.IsNullOrEmpty(text))
            return runs;

        var cursor = 0;

        foreach (Match match in InlineRegex().Matches(text))
        {
            if (match.Index > cursor)
                runs.Add(new MarkdownInlineRun(text[cursor..match.Index], baseStyle));

            if (match.Groups["code"].Success)
            {
                runs.Add(new MarkdownInlineRun(match.Groups["code"].Value,
                    baseStyle | MarkdownInlineStyle.Code));
            }
            else if (match.Groups["bi"].Success)
            {
                runs.AddRange(Parse(match.Groups["bi"].Value,
                    baseStyle | MarkdownInlineStyle.Bold | MarkdownInlineStyle.Italic));
            }
            else if (match.Groups["b"].Success || match.Groups["b2"].Success)
            {
                var inner = match.Groups["b"].Success ? match.Groups["b"].Value : match.Groups["b2"].Value;
                runs.AddRange(Parse(inner, baseStyle | MarkdownInlineStyle.Bold));
            }
            else if (match.Groups["s"].Success)
            {
                runs.AddRange(Parse(match.Groups["s"].Value, baseStyle | MarkdownInlineStyle.Strike));
            }
            else if (match.Groups["ltext"].Success)
            {
                runs.AddRange(Parse(match.Groups["ltext"].Value, baseStyle));
                runs.Add(new MarkdownInlineRun($"({match.Groups["lurl"].Value})",
                    baseStyle | MarkdownInlineStyle.Url));
            }
            else if (match.Groups["i"].Success || match.Groups["i2"].Success)
            {
                var inner = match.Groups["i"].Success ? match.Groups["i"].Value : match.Groups["i2"].Value;
                runs.AddRange(Parse(inner, baseStyle | MarkdownInlineStyle.Italic));
            }

            cursor = match.Index + match.Length;
        }

        if (cursor < text.Length)
            runs.Add(new MarkdownInlineRun(text[cursor..], baseStyle));

        return runs;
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
