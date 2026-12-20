using System.Buffers;
using System.Text;

namespace Altlas.Ui;

/// <summary>A half-open range of characters inside a string.</summary>
/// <param name="Start">Index of the first character.</param>
/// <param name="Length">Number of characters in the range.</param>
internal readonly record struct TextRange(int Start, int Length)
{
    public string Slice(string text) => text.Substring(Start, Length);
}

/// <summary>
/// Breaks text into lines that fit a terminal width, measured in display cells rather than
/// characters. A CJK glyph occupies two cells and an emoji two more, so counting UTF-16 units
/// would let a Chinese paragraph overflow the console and wrap wherever the terminal felt
/// like it. Breaks happen at spaces; a word longer than the line is split mid-word, and a
/// wide glyph that cannot fit the remaining budget starts a new line instead of overflowing.
/// </summary>
internal static class TextWrap
{
    /// <summary>
    /// Splits <paramref name="text"/> into trimmed ranges; the first range is bounded by
    /// <paramref name="firstWidth"/>, the rest by <paramref name="width"/>. Ranges are
    /// returned instead of strings so a caller can re-attach per-character styling.
    /// </summary>
    public static List<TextRange> Segments(string text, int firstWidth, int width)
    {
        var segments = new List<TextRange>();
        if (string.IsNullOrEmpty(text))
        {
            segments.Add(new TextRange(0, 0));
            return segments;
        }

        var first = Math.Max(1, firstWidth);
        var rest = Math.Max(1, width);
        var position = 0;

        while (position < text.Length)
        {
            // The space a line broke on belongs to neither line.
            while (position < text.Length && text[position] == ' ')
                position++;

            if (position >= text.Length)
                break;

            var budget = segments.Count == 0 ? first : rest;
            var start = position;
            var index = start;
            var cells = 0;
            var space = -1;

            while (index < text.Length)
            {
                var status = Rune.DecodeFromUtf16(text.AsSpan(index), out var rune, out var consumed);
                if (status != OperationStatus.Done)
                {
                    rune = Rune.ReplacementChar;
                    consumed = 1;
                }

                var cellWidth = DisplayWidth.Of(rune);

                // index > start keeps a single glyph wider than the budget on its own line
                // rather than looping forever without consuming it.
                if (cells + cellWidth > budget && index > start)
                    break;

                cells += cellWidth;
                if (rune.Value == ' ')
                    space = index;

                index += consumed;
            }

            int end;
            int next;

            if (index >= text.Length)
            {
                end = text.Length;
                next = text.Length;
            }
            else if (text[index] == ' ')
            {
                end = index;
                next = index + 1;
            }
            else if (space >= start)
            {
                // Break at the last space rather than in the middle of a word.
                end = space;
                next = space + 1;
            }
            else
            {
                end = index;
                next = index;
            }

            while (end > start && text[end - 1] == ' ')
                end--;

            segments.Add(new TextRange(start, end - start));
            position = next;
        }

        if (segments.Count == 0)
            segments.Add(new TextRange(0, 0));

        return segments;
    }

    /// <summary>Materializes <see cref="Segments"/> as plain strings.</summary>
    public static List<string> Lines(string text, int firstWidth, int width)
    {
        var segments = Segments(text, firstWidth, width);
        var lines = new List<string>(segments.Count);
        foreach (var segment in segments)
            lines.Add(segment.Slice(text));

        return lines;
    }
}
