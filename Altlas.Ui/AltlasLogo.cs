namespace Altlas.Ui;

/// <summary>
/// The pixel-art "ALTLAS" wordmark printed by the startup banner. Each glyph is a 5×7 bitmap;
/// '#' marks a lit pixel. Lit pixels are drawn two cells wide so they look roughly square in a
/// terminal cell grid, and shrink to one cell when the console is too narrow for the full size.
/// </summary>
public static class AltlasLogo
{
    private const int GlyphGap = 2;
    private const int WideWidth = 72;

    private static readonly IReadOnlyDictionary<char, string[]> Glyphs = new Dictionary<char, string[]>
    {
        ['A'] = [".###.", "#...#", "#...#", "#####", "#...#", "#...#", "#...#"],
        ['L'] = ["#....", "#....", "#....", "#....", "#....", "#....", "#####"],
        ['T'] = ["#####", "..#..", "..#..", "..#..", "..#..", "..#..", "..#.."],
        ['S'] = [".####", "#....", "#....", ".###.", "....#", "....#", "####."],
    };

    /// <summary>Returns the wordmark as printable lines for a console of the given width.</summary>
    public static IReadOnlyList<string> Lines(bool unicode, int consoleWidth)
    {
        var lit = unicode ? "█" : "#";
        var scale = consoleWidth >= WideWidth ? 2 : 1;
        var gap = new string(' ', GlyphGap);
        var word = "ALTLAS";

        var lines = new List<string>(7);
        for (var row = 0; row < 7; row++)
        {
            var parts = word.Select(letter => RenderRow(Glyphs[letter][row], lit, scale));
            lines.Add(string.Join(gap, parts));
        }

        return lines;
    }

    private static string RenderRow(string bits, string lit, int scale)
    {
        var cells = new System.Text.StringBuilder(bits.Length * scale);
        foreach (var bit in bits)
        {
            var cell = bit == '#' ? string.Concat(Enumerable.Repeat(lit, scale)) : new string(' ', scale);
            cells.Append(cell);
        }

        return cells.ToString();
    }
}
