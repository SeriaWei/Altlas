using System.Text;

namespace Altlas.Tools;

/// <summary>
/// Encoding detection for the write side of the file tools.
/// </summary>
/// <remarks>
/// The read side already honours a byte-order mark (see <see cref="ReadFileTool"/>).
/// The write side must match it: re-encoding a UTF-16 file as UTF-8, or dropping a
/// UTF-8 BOM, is a silent corruption the user has no reason to look for. New files use
/// UTF-8 without a BOM.
/// </remarks>
internal static class FileEncoding
{
    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Returns the encoding an existing file is written with: its BOM decides, and a file
    /// without one is plain UTF-8 (no BOM).
    /// </summary>
    public static Encoding Detect(string path)
    {
        Span<byte> head = stackalloc byte[4];
        int read;

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            read = fs.Read(head);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Unreadable: fall back to UTF-8 without BOM; the write itself will surface
            // the real failure through the tool's error path.
            return Utf8NoBom;
        }

        if (read >= 4 && head[0] == 0xFF && head[1] == 0xFE && head[2] == 0x00 && head[3] == 0x00)
            return Encoding.UTF32; // UTF-32 LE

        if (read >= 4 && head[0] == 0x00 && head[1] == 0x00 && head[2] == 0xFE && head[3] == 0xFF)
            return new UTF32Encoding(bigEndian: true, byteOrderMark: true);

        if (read >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF)
            return Utf8WithBom;

        if (read >= 2 && head[0] == 0xFF && head[1] == 0xFE)
            return Encoding.Unicode; // UTF-16 LE

        if (read >= 2 && head[0] == 0xFE && head[1] == 0xFF)
            return Encoding.BigEndianUnicode; // UTF-16 BE

        return Utf8NoBom;
    }

    /// <summary>
    /// Writes <paramref name="content"/> to <paramref name="path"/>, keeping the file's
    /// existing encoding when it exists and using UTF-8 without a BOM for a new file.
    /// </summary>
    public static void WriteAllText(string path, string content)
        => File.WriteAllText(path, content, File.Exists(path) ? Detect(path) : Utf8NoBom);
}
