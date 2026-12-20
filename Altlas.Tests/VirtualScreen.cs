using System.Text;

namespace Altlas.Tests;

/// <summary>
/// Renders the raw byte stream a renderer produced into the text a terminal would actually
/// display, by modelling the cursor.
///
/// Asserting on the raw stream is not enough for anything redrawn in place: a sequence that
/// writes a line and then erases it still contains the line, so a test looking for the text
/// passes while the screen is blank. This replays <c>\r</c>, <c>\n</c> and the cursor /
/// erase escapes the renderer uses (SGR is ignored - it occupies no cell) so assertions can
/// be made against the visible result.
/// </summary>
internal static class VirtualScreen
{
    /// <summary>Replays <paramref name="stream"/> and returns every row of the resulting screen.</summary>
    public static string Render(string stream, int width)
    {
        var rows = new List<StringBuilder> { new() };
        var row = 0;
        var column = 0;

        for (var i = 0; i < stream.Length; i++)
        {
            var c = stream[i];

            if (c == '\x1b' && i + 1 < stream.Length && stream[i + 1] == '[')
            {
                i = ApplySequence(stream, i, ref row, ref column, rows);
                continue;
            }

            if (c == '\r')
            {
                column = 0;
                continue;
            }

            if (c == '\n')
            {
                row++;
                while (rows.Count <= row)
                    rows.Add(new StringBuilder());
                column = 0;
                continue;
            }

            // Auto-wrap: a full row continues on the next one, which is what makes an
            // unclipped notice land on a fresh line.
            if (column >= width)
            {
                row++;
                while (rows.Count <= row)
                    rows.Add(new StringBuilder());
                column = 0;
            }

            var current = rows[row];
            while (current.Length < column)
                current.Append(' ');

            if (column < current.Length)
                current[column] = c;
            else
                current.Append(c);

            column++;
        }

        var sb = new StringBuilder();
        foreach (var line in rows)
            sb.Append(line).Append('\n');

        return sb.ToString();
    }

    /// <summary>Applies one CSI sequence, returning the index of its final byte.</summary>
    private static int ApplySequence(string stream, int start, ref int row, ref int column, List<StringBuilder> rows)
    {
        var i = start + 2;
        var digits = new StringBuilder();

        // Private-mode sequences (for example DEC 2026 synchronized output) do not move the
        // cursor or change cells; skip them instead of printing their payload as text.
        if (i < stream.Length && stream[i] == '?')
        {
            while (i < stream.Length && !char.IsLetter(stream[i]))
                i++;

            return i;
        }

        while (i < stream.Length && (char.IsAsciiDigit(stream[i]) || stream[i] == ';'))
            digits.Append(stream[i++]);

        if (i >= stream.Length)
            return i;

        var count = digits.Length > 0 && int.TryParse(digits.ToString().Split(';')[0], out var n) && n > 0 ? n : 1;
        var current = rows[row];

        switch (stream[i])
        {
            case 'K':
                // Erase from the cursor to the end of the line.
                if (current.Length > column)
                    current.Length = column;
                break;

            case 'A':
                row = Math.Max(0, row - count);
                break;

            case 'B':
                row += count;
                while (rows.Count <= row)
                    rows.Add(new StringBuilder());
                break;

            case 'C':
                column += count;
                break;

            case 'G':
                column = Math.Max(0, count - 1);
                break;

            case 'J':
                // ED 0: erase from the cursor to the end of the screen, keeping earlier rows.
                if (current.Length > column)
                    current.Length = column;
                if (row + 1 < rows.Count)
                    rows.RemoveRange(row + 1, rows.Count - row - 1);
                break;

            case 'H':
                row = 0;
                column = 0;
                break;
        }

        return i;
    }
}
