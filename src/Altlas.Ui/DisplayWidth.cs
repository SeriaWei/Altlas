using System.Globalization;
using System.Text;

namespace Altlas.Ui;

/// <summary>
/// Measures how many terminal columns text occupies. Most characters take one column,
/// East Asian wide/fullwidth characters and emoji take two, and combining marks take
/// none. The line editor needs this to place the caret and wrap long input: counting
/// UTF-16 units (or even code points) puts the caret in the wrong column as soon as the
/// user types Chinese, Japanese or Korean text.
/// </summary>
public static class DisplayWidth
{
    /// <summary>Number of terminal columns <paramref name="text"/> occupies.</summary>
    public static int Of(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        var width = 0;
        foreach (var rune in text.EnumerateRunes())
            width += Of(rune);

        return width;
    }

    /// <summary>Number of terminal columns a single rune occupies.</summary>
    public static int Of(Rune rune)
    {
        var value = rune.Value;

        // C0/C1 control characters are not printed.
        if (value < 0x20 || (value >= 0x7F && value < 0xA0))
            return 0;

        switch (Rune.GetUnicodeCategory(rune))
        {
            // Combining marks and zero-width formatting characters (ZWJ, ZWSP, ...)
            // render on top of the previous cell instead of advancing the cursor.
            case UnicodeCategory.NonSpacingMark:
            case UnicodeCategory.EnclosingMark:
            case UnicodeCategory.Format:
                return 0;
        }

        return IsWide(value) ? 2 : 1;
    }

    /// <summary>
    /// True for East Asian wide/fullwidth ranges and the common emoji blocks. This is the
    /// subset of Unicode that terminals draw in two cells.
    /// </summary>
    private static bool IsWide(int value)
    {
        return value is
            >= 0x1100 and <= 0x115F or   // Hangul Jamo (leading consonants)
            >= 0x2E80 and <= 0x303E or   // CJK radicals, Kangxi, CJK symbols
            >= 0x3041 and <= 0x33FF or   // Hiragana, Katakana, Bopomofo, CJK compat
            >= 0x3400 and <= 0x4DBF or   // CJK Unified Ideographs Extension A
            >= 0x4E00 and <= 0x9FFF or   // CJK Unified Ideographs
            >= 0xA000 and <= 0xA4CF or   // Yi syllables
            >= 0xA960 and <= 0xA97F or   // Hangul Jamo Extended-A
            >= 0xAC00 and <= 0xD7A3 or   // Hangul syllables
            >= 0xF900 and <= 0xFAFF or   // CJK Compatibility Ideographs
            >= 0xFE10 and <= 0xFE19 or   // Vertical forms
            >= 0xFE30 and <= 0xFE6F or   // CJK Compatibility Forms
            >= 0xFF00 and <= 0xFF60 or   // Fullwidth forms
            >= 0xFFE0 and <= 0xFFE6 or   // Fullwidth signs
            >= 0x1B000 and <= 0x1B2FF or // Kana supplement/extended
            >= 0x1F300 and <= 0x1F64F or // Emoji (misc symbols and pictographs, emoticons)
            >= 0x1F900 and <= 0x1F9FF or // Supplemental symbols and pictographs
            >= 0x1FA70 and <= 0x1FAFF or // Symbols and pictographs extended-A
            >= 0x20000 and <= 0x3FFFD;   // CJK Unified Ideographs Extension B and beyond
    }
}
