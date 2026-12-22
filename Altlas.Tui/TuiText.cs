using System.Text;
using Terminal.Gui.Drawing;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace Altlas.Tui;

/// <summary>Shared text and color helpers for the Terminal.Gui host.</summary>
internal static class TuiText
{
    /// <summary>
    /// <see cref="Terminal.Gui"/> rejects raw control characters, so tabs expand to spaces and every
    /// other control character is dropped.
    /// </summary>
    public static string Sanitize(string text)
    {
        if (!text.Any(char.IsControl))
            return text;

        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch == '\t')
                builder.Append("    ");
            else if (!char.IsControl(ch))
                builder.Append(ch);
        }

        return builder.ToString();
    }

    /// <summary>Returns a copy of <paramref name="line"/> whose span text is safe to draw.</summary>
    public static StyledLine Sanitize(StyledLine line)
    {
        if (line.Spans.All(span => !span.Text.Any(char.IsControl)))
            return line;

        return new StyledLine(line.Spans.Select(span => span with { Text = Sanitize(span.Text) }).ToList());
    }

    /// <summary>Maps a styled span to the Terminal.Gui attribute used to draw it.</summary>
    public static Attribute ToAttribute(StyledSpan span) =>
        new(ToColor(span.Role), Color.None, ToTextStyle(span.Style));

    private static Color ToColor(TextRole role) => role switch
    {
        TextRole.Muted => Color.Gray,
        TextRole.Accent => Color.Cyan,
        TextRole.Heading => Color.White,
        TextRole.Code => Color.Yellow,
        TextRole.Link => Color.Blue,
        TextRole.Quote => Color.Gray,
        TextRole.Success => Color.Green,
        TextRole.Warning => Color.Yellow,
        TextRole.Error => Color.Red,
        TextRole.User => Color.Cyan,
        _ => Color.None,
    };

    private static Terminal.Gui.Drawing.TextStyle ToTextStyle(TextStyle style)
    {
        var result = Terminal.Gui.Drawing.TextStyle.None;
        if (style.HasFlag(TextStyle.Bold))
            result |= Terminal.Gui.Drawing.TextStyle.Bold;
        if (style.HasFlag(TextStyle.Italic))
            result |= Terminal.Gui.Drawing.TextStyle.Italic;
        if (style.HasFlag(TextStyle.Strike))
            result |= Terminal.Gui.Drawing.TextStyle.Strikethrough;
        return result;
    }
}
