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

    public string Prompt => Unicode ? "❯ " : "> ";
    public string Bullet => Unicode ? "• " : "* ";
    public string ToolArrow => Unicode ? "→ " : "-> ";
    public string ResultOk => Unicode ? "✓ " : "OK ";
    public string ResultFail => Unicode ? "✗ " : "XX ";
    public string ResultWarn => Unicode ? "⚠ " : "!! ";
    public string Accent => Unicode ? "⚡ " : "* ";
    /// <summary>Prefix of the live indicator shown at the prompt while background work runs.</summary>
    public string BusyIcon => Unicode ? "⏳ " : "* ";
    /// <summary>Separator between the parts of the live busy indicator.</summary>
    public string StatusSeparator => Unicode ? " ﾷ " : " | ";
    public string ThinkingOpen => Unicode ? "── thinking ──" : "-- thinking --";
    public string ThinkingClose => Unicode ? "── end thinking ──" : "-- end thinking --";
    public string Ellipsis => "...";
    public string Separator => Unicode ? "│ " : "| ";
    public char Horizontal => Unicode ? '─' : '-';

    public string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..Math.Max(0, max - 1)] + (Unicode ? "…" : ">");
}

/// <summary>
/// Minimal ANSI escape-sequence helper. Used for the streaming paths where Spectre's
/// markup parsing would add latency; all layout goes through Spectre instead.
/// </summary>
public static class Ansi
{
    public const string Reset = "\x1b[0m";
    public const string ClearToEndOfLine = "\x1b[K";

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