namespace Altlas.Tui;

/// <summary>Semantic color role of a span. The inline host maps each role to a Terminal.Gui attribute.</summary>
public enum TextRole
{
    Body,
    Muted,
    Accent,
    Heading,
    Code,
    Link,
    Quote,
    Success,
    Warning,
    Error,
    User,
}

/// <summary>Font emphasis of a span.</summary>
[Flags]
public enum TextStyle
{
    None = 0,
    Bold = 1,
    Italic = 2,
    Strike = 4,
}

/// <summary>A run of text sharing one role and emphasis.</summary>
public sealed record StyledSpan(string Text, TextRole Role = TextRole.Body, TextStyle Style = TextStyle.None);

/// <summary>One printed line made of styled spans. Contains no terminal escape sequences.</summary>
public sealed record StyledLine(IReadOnlyList<StyledSpan> Spans)
{
    public static StyledLine Empty { get; } = new([]);

    public static StyledLine Of(string text, TextRole role = TextRole.Body, TextStyle style = TextStyle.None) =>
        new([new StyledSpan(text, role, style)]);

    /// <summary>Concatenated text of all spans, without styling.</summary>
    public string Text => string.Concat(Spans.Select(s => s.Text));
}
