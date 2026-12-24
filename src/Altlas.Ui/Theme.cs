using System.Text;

namespace Altlas.Ui;

/// <summary>
/// Glyphs and colors used across the console UI. Every glyph has an ASCII fallback so
/// the UI stays readable on consoles that cannot render Unicode.
/// </summary>
public sealed class Theme
{
    public Theme(ConsoleCapabilities capabilities)
    {
        Unicode = capabilities.Unicode;
    }

    /// <summary>True when box-drawing characters and icons may be used.</summary>
    public bool Unicode { get; }

    public string Prompt => string.Empty;
    public string Bullet => Unicode ? "• " : "* ";
    public string ToolArrow => Unicode ? "→ " : "-> ";
    /// <summary>Arrow for a tool that takes agent input and acts on the workspace or user.</summary>
    public string ToolArrowIn => Unicode ? "→" : "->";
    /// <summary>Arrow for a tool that returns data to the agent (list, read, search).</summary>
    public string ToolArrowOut => Unicode ? "←" : "<-";
    public string ResultOk => Unicode ? "✓ " : "OK ";
    public string ResultFail => Unicode ? "✗ " : "XX ";
    public string ResultWarn => Unicode ? "⚠ " : "!! ";
    public string Accent => Unicode ? "⚡ " : "* ";
    /// <summary>Prefix of the live indicator shown at the prompt while background work runs.</summary>
    public string BusyIcon => Unicode ? "⏳ " : "* ";
    /// <summary>
    /// Frames of the small animated spinner shown above the input box while a turn is running.
    /// The live prompt repaints several times a second, so cycling the frame animates it.
    /// </summary>
    public IReadOnlyList<string> BusyFrames => Unicode ? UnicodeBusyFrames : AsciiBusyFrames;
    private static readonly string[] UnicodeBusyFrames = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"];
    private static readonly string[] AsciiBusyFrames = ["|", "/", "-", "\\"];
    /// <summary>Prefix of the live line that counts a streaming edit's received lines.</summary>
    public string ProgressIcon => Unicode ? "✎ " : "* ";
    /// <summary>Separator between the parts of the live busy indicator.</summary>
    public string StatusSeparator => Unicode ? " · " : " | ";
    public string ThinkingOpen => Unicode ? "── thinking ──" : "-- thinking --";
    public string ThinkingClose => Unicode ? "── end thinking ──" : "-- end thinking --";
    public string Ellipsis => Unicode ? "…" : ">";
    public string Separator => Unicode ? "│ " : "| ";
    public char Horizontal => Unicode ? '─' : '-';

    // --- Markdown blocks (code boxes and tables) ---

    public string BoxHorizontal => Unicode ? "─" : "-";
    public string BoxVertical => Unicode ? "│" : "|";
    public string BoxTopLeft => Unicode ? "┌" : "+";
    public string BoxTopRight => Unicode ? "┐" : "+";
    public string BoxBottomLeft => Unicode ? "└" : "+";
    public string BoxBottomRight => Unicode ? "┘" : "+";
    public string BoxCross => Unicode ? "┼" : "+";

    /// <summary>Bullet glyph for the given list nesting level (0 is the outermost).</summary>
    public string BulletAt(int depth) => depth switch
    {
        0 => Bullet,
        1 => Unicode ? "◦ " : "- ",
        _ => Unicode ? "▪ " : "> ",
    };

    /// <summary>Marker of an unchecked task-list item.</summary>
    public string TaskOpen => Unicode ? "☐ " : "[ ] ";

    /// <summary>Marker of a checked task-list item.</summary>
    public string TaskDone => Unicode ? "☑ " : "[x] ";

    /// <summary>
    /// Clips <paramref name="value"/> to at most <paramref name="max"/> terminal columns.
    /// Measured in display cells rather than characters: a CJK glyph or an emoji occupies two
    /// columns, so counting characters would let the result overflow the console width and
    /// wrap - which is exactly what breaks a line that is redrawn in place. The ellipsis is a
    /// single cell and is always counted inside the budget, so a narrow window never exceeds
    /// <paramref name="max"/>.
    /// </summary>
    public string Truncate(string value, int max)
    {
        if (max <= 0)
            return string.Empty;

        if (DisplayWidth.Of(value) <= max)
            return value;

        // The ellipsis itself takes a cell, so leave room for it. On a window exactly one
        // cell wide there is nothing left but the marker; anything narrower cannot show more.
        var suffix = Ellipsis;
        var suffixWidth = DisplayWidth.Of(suffix);
        if (max <= suffixWidth)
            return suffix;

        var budget = max - suffixWidth;
        var sb = new StringBuilder(value.Length);
        var used = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var width = DisplayWidth.Of(rune);
            if (used + width > budget)
                break;

            sb.Append(rune.ToString());
            used += width;
        }

        return sb.Append(suffix).ToString();
    }
}

/// <summary>
/// Minimal ANSI escape-sequence helper. Used for the streaming paths where Spectre's
/// markup parsing would add latency; all layout goes through Spectre instead.
/// </summary>
public static class Ansi
{
    public const string Reset = "\x1b[0m";
    public const string ClearToEndOfLine = "\x1b[K";
    // Note: \x1b7 would be parsed as the single Unicode character U+01B7, so the
    // terminator must start a fresh escape.
    public const string SaveCursor = "\u001b7";
    public const string RestoreCursor = "\u001b8";

    /// <summary>Enables bracketed paste so multiline pastes arrive as one marked chunk.</summary>
    public const string EnableBracketedPaste = "\x1b[?2004h";

    /// <summary>Disables bracketed paste on teardown.</summary>
    public const string DisableBracketedPaste = "\x1b[?2004l";

    /// <summary>
    /// DEC private mode 2026: the terminal applies everything between begin and end as one
    /// frame. Supported terminals stop showing a half-erased preview during an in-place
    /// redraw; terminals that do not know the mode ignore it.
    /// </summary>
    public const string SynchronizedUpdateBegin = "\x1b[?2026h";
    public const string SynchronizedUpdateEnd = "\x1b[?2026l";

    public static string Dim(string text) => Wrap(text, "2");
    public static string Bold(string text) => Wrap(text, "1");
    public static string Italic(string text) => Wrap(text, "3");
    public static string Strikethrough(string text) => Wrap(text, "9");
    public static string Red(string text) => Wrap(text, "31");
    public static string Green(string text) => Wrap(text, "32");
    public static string Yellow(string text) => Wrap(text, "33");
    public static string Blue(string text) => Wrap(text, "34");
    public static string Magenta(string text) => Wrap(text, "35");
    public static string Cyan(string text) => Wrap(text, "36");
    public static string Gray(string text) => Wrap(text, "90");
    public static string BoldRed(string text) => Wrap(text, "1;31");
    public static string BoldGreen(string text) => Wrap(text, "1;32");
    public static string BoldYellow(string text) => Wrap(text, "1;33");
    public static string BoldBlue(string text) => Wrap(text, "1;34");
    public static string BoldCyan(string text) => Wrap(text, "1;36");

    /// <summary>Wraps <paramref name="text"/> in the given SGR codes.</summary>
    public static string Wrap(string text, params string[] codes)
    {
        if (codes.Length == 0 || string.IsNullOrEmpty(text))
            return text;

        return $"\x1b[{string.Join(';', codes)}m{text}{Reset}";
    }

    /// <summary>Removes every ANSI escape sequence from <paramref name="text"/>.</summary>
    public static string Strip(string text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('\x1b') < 0)
            return text;

        var sb = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\x1b')
            {
                sb.Append(text[i]);
                continue;
            }

            // Skip until the terminator ('m' for SGR, or a two-character final byte).
            i++;
            while (i < text.Length && text[i] != 'm' && !char.IsLetter(text[i]))
                i++;
        }

        return sb.ToString();
    }
}