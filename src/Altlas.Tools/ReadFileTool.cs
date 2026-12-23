using System.ComponentModel;
using System.Text;

using Altlas.Core;

namespace Altlas.Tools;

/// <summary>
/// Reads a file and returns its content with line numbers.
/// Supports reading a range of lines for large files.
/// </summary>
/// <remarks>
/// Reads are streamed line by line and capped per call (<see cref="MaxLines"/>
/// lines / <see cref="MaxChars"/> characters), so a huge log or a stray binary
/// can never flood the conversation. When a read is truncated the result says
/// exactly where to continue with <c>offset</c>. Line numbers and <c>offset</c>
/// are both 1-based and always agree with each other. Encoding is detected
/// automatically: a UTF-8/16/32 byte-order mark wins, otherwise UTF-8.
/// </remarks>
public sealed class ReadFileTool : ToolBase
{
    /// <summary>Maximum lines returned by a single call.</summary>
    internal const int MaxLines = 2000;

    /// <summary>Maximum line-content characters returned by a single call.</summary>
    internal const int MaxChars = 32_000;

    private const string TruncationMarker = "...[truncated]";

    private readonly WorkspaceContext _workspace;

    public ReadFileTool(WorkspaceContext workspace) : base("ReadFile", nameof(Read))
    {
        _workspace = workspace;
    }

    public ReadFileTool(string workingDirectory) : this(new WorkspaceContext(workingDirectory)) { }

    [Description("Read a file with line numbers (1-based; offset matches the displayed numbers). Encoding is auto-detected (BOM, else UTF-8). A single call returns at most 2000 lines / 32000 characters; when truncated, the result says where to continue with offset.")]
    public Task<string> Read(
        [Description("File path, relative to the working directory or absolute.")] string path,
        [Description("1-based first line to read. Default: 1.")] int offset = 1,
        [Description("Max lines to return; -1 = up to the per-call cap (2000). Default: -1.")] int limit = -1)
    {
        var fullPath = _workspace.Resolve(path);

        if (!File.Exists(fullPath))
            return Task.FromResult($"[ERROR] File not found: {fullPath}");

        try
        {
            // Binary probe before decoding: reading a .dll or an image as text
            // would flood the context with garbage. Same NUL-byte heuristic
            // Grep uses - except that a UTF-16/32 byte-order mark means the NUL
            // bytes are legitimate encoding, not binary garbage (Windows
            // PowerShell writes UTF-16 by default).
            using (var probe = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var buffer = new byte[Math.Min(8192, probe.Length)];
                var read = probe.Read(buffer, 0, buffer.Length);

                bool hasUnicodeBom = read switch
                {
                    >= 4 when buffer[0] == 0xFF && buffer[1] == 0xFE && buffer[2] == 0x00 && buffer[3] == 0x00 => true, // UTF-32 LE
                    >= 4 when buffer[0] == 0x00 && buffer[1] == 0x00 && buffer[2] == 0xFE && buffer[3] == 0xFF => true, // UTF-32 BE
                    >= 2 when buffer[0] == 0xFF && buffer[1] == 0xFE => true, // UTF-16 LE
                    >= 2 when buffer[0] == 0xFE && buffer[1] == 0xFF => true, // UTF-16 BE
                    _ => false,
                };

                if (!hasUnicodeBom && buffer.AsSpan(0, read).IndexOf((byte)0) >= 0)
                    return Task.FromResult($"[ERROR] Binary file: {fullPath} ({probe.Length:N0} bytes). Its content cannot be displayed as text.");
            }

            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            // No explicit encoding: BOM detection (UTF-8/16/32) wins, otherwise UTF-8.
            using var reader = new StreamReader(fs);

            // Skip to the requested first line, counting as we go so an offset
            // beyond EOF can still report the file's true length.
            var startLine = Math.Max(1, offset); // tolerate 0/negative as "from the top"
            int linesRead = 0;
            string? line;
            while (linesRead < startLine - 1 && (line = reader.ReadLine()) != null)
                linesRead++;

            if (linesRead < startLine - 1)
                return Task.FromResult($"[File: {fullPath}]\n(empty - offset {startLine} beyond end of file)\n[Total lines: {linesRead}]");

            // Stream the requested window instead of loading the whole file, and
            // stop at the per-call caps so one read can never flood the context.
            var effectiveLimit = limit < 0 ? MaxLines : Math.Min(limit, MaxLines);
            var shown = new List<(int Number, string Text)>();
            int chars = 0;
            bool reachedEof = false;
            int truncatedLineNo = 0;

            while (shown.Count < effectiveLimit)
            {
                line = reader.ReadLine();
                if (line == null)
                {
                    reachedEof = true;
                    break;
                }
                linesRead++;

                if (chars + line.Length > MaxChars)
                {
                    // Keep a prefix of the offending line so the model still sees
                    // something, and point offset back at this line.
                    var room = MaxChars - chars;
                    if (room > 0)
                        shown.Add((linesRead, line[..room] + TruncationMarker));
                    truncatedLineNo = linesRead;
                    break;
                }

                shown.Add((linesRead, line));
                chars += line.Length;
            }

            // Total lines: the file ended within the window, or we stream-count
            // the remainder (no memory cost, keeps the "total N lines" footer).
            int totalLines = linesRead;
            bool moreRemain = false;
            if (!reachedEof || truncatedLineNo > 0)
            {
                while (reader.ReadLine() != null)
                {
                    totalLines++;
                    moreRemain = true;
                }
            }

            var sb = new StringBuilder();
            sb.AppendLine($"[File: {fullPath}]");
            foreach (var (no, text) in shown)
                sb.AppendLine($"{no,5} | {text}");

            if (truncatedLineNo > 0)
            {
                // Re-reading the same window would truncate this line again, so
                // the hint skips past it rather than looping.
                sb.AppendLine($"[{shown.Count} lines shown, total {totalLines} lines - line {truncatedLineNo} exceeded the {MaxChars}-character per-call limit and was truncated; use offset={truncatedLineNo + 1} to continue]");
                _workspace.FileReads?.Record(fullPath);
                return Task.FromResult(sb.ToString());
            }

            if (moreRemain)
            {
                var nextOffset = shown.Count > 0 ? shown[^1].Number + 1 : linesRead + 1;
                sb.AppendLine($"[{shown.Count} lines shown, total {totalLines} lines - use offset={nextOffset} to continue]");
            }
            else
            {
                sb.AppendLine($"[{shown.Count} lines shown, total {totalLines} lines]");
            }

            _workspace.FileReads?.Record(fullPath);
            return Task.FromResult(sb.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Task.FromResult($"[ERROR] Failed to read {fullPath}: {ex.Message}");
        }
    }

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args)
    {
        if (args.Path("path", _workspace.CurrentDirectory) is not { } path)
            return ToolDisplay.Generic(args);

        // The line range is a suffix of the path, not a separate field: src/a.cs:100-149.
        var range = ReadRange(args);
        return range is null ? path : $"{path}{range}";
    }

    private static string? ReadRange(ToolCallArguments args)
    {
        var offset = args.Int("offset");
        var limit = args.Int("limit");

        if (offset is > 1 && limit is > 0)
            return $":{offset}-{offset + limit - 1}";
        if (offset is > 1)
            return $":{offset}";
        if (limit is > 0)
            return $":1-{limit}";

        return null;
    }

    /// <inheritdoc/>
    public override string FormatResult(object? result)
    {
        // Show errors, suppress successful reads (the model already has the content)
        var str = result?.ToString() ?? "";
        return str.StartsWith("[ERROR]") ? str : "";
    }
}