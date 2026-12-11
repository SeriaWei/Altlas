using System.Text;

namespace Altlas.Tools;

/// <summary>
/// Shared helpers for line-ending tolerant text handling.
/// Files may use CRLF, CR, or LF; tool input typically uses LF, so matching
/// and writing must not depend on the exact line-ending style.
/// </summary>
internal static class LineEndings
{
    /// <summary>
    /// Normalizes all line endings (CRLF, CR, LF) to LF.
    /// </summary>
    public static string Normalize(string text)
    {
        if (text.IndexOf('\r') < 0)
            return text;

        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '\r')
            {
                sb.Append(text[i]);
                continue;
            }

            sb.Append('\n');
            if (i + 1 < text.Length && text[i + 1] == '\n')
                i++;
        }
        return sb.ToString();
    }

    /// <summary>
    /// Detects the dominant line ending in <paramref name="text"/>: CRLF when
    /// CRLF pairs are at least as common as other line endings, otherwise LF.
    /// Falls back to LF when the text contains no line endings at all.
    /// </summary>
    public static string Detect(string text)
    {
        int crlf = 0, lf = 0, cr = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                lf++;
            }
            else if (text[i] == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    crlf++;
                    i++;
                }
                else
                {
                    cr++;
                }
            }
        }

        if (crlf == 0 && lf == 0 && cr == 0)
            return "\n";

        return crlf >= lf + cr ? "\r\n" : "\n";
    }

    /// <summary>
    /// Converts all line endings in <paramref name="text"/> to <paramref name="newLine"/>.
    /// </summary>
    public static string Convert(string text, string newLine)
    {
        var normalized = Normalize(text);
        return newLine == "\n"
            ? normalized
            : normalized.Replace("\n", newLine, StringComparison.Ordinal);
    }
}