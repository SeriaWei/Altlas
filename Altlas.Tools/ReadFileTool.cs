using System.ComponentModel;
using System.Text;

using Altlas.Core;

namespace Altlas.Tools;

/// <summary>
/// Reads a file and returns its content with line numbers.
/// Supports reading a range of lines for large files.
/// </summary>
public sealed class ReadFileTool : IToolFormatter
{
    private readonly string _workingDirectory;

    public ReadFileTool(string workingDirectory)
    {
        _workingDirectory = workingDirectory;
    }

    [Description("Read a file with line numbers. Use offset/limit for large files.")]
    public Task<string> Read(
        [Description("File path, relative to the working directory or absolute.")] string path,
        [Description("Text encoding. Default: utf-8.")] string encoding = "utf-8",
        [Description("0-based first line. Default: 0.")] int offset = 0,
        [Description("Max lines; -1 = all remaining. Default: -1.")] int limit = -1)
    {
        var fullPath = Path.IsPathRooted(path)
            ? path
            : Path.Combine(_workingDirectory, path);

        if (!File.Exists(fullPath))
            return Task.FromResult($"[ERROR] File not found: {fullPath}");

        string[] lines;
        try
        {
            lines = File.ReadAllLines(fullPath, System.Text.Encoding.GetEncoding(encoding));
        }
        catch (Exception ex)
        {
            return Task.FromResult($"[ERROR] Failed to read {fullPath}: {ex.Message}");
        }

        var totalLines = lines.Length;
        var startIndex = Math.Max(0, offset);

        if (startIndex >= totalLines)
            return Task.FromResult($"[File: {fullPath}]\n(empty - offset {startIndex} beyond end of file)\n[Total lines: {totalLines}]");

        var endIndex = limit < 0 ? totalLines : Math.Min(startIndex + limit, totalLines);
        var actualStart = startIndex + 1; // 1-based display

        var sb = new StringBuilder();
        sb.AppendLine($"[File: {fullPath}]");

        for (int i = startIndex; i < endIndex; i++)
        {
            // Right-align line numbers in a 5-char field, like code editors
            sb.AppendLine($"{i + 1,5} | {lines[i]}");
        }

        sb.AppendLine($"[{endIndex - startIndex} lines shown, total {totalLines} lines]");

        return Task.FromResult(sb.ToString());
    }

    /// <inheritdoc/>
    public string FormatResult(object? result)
    {
        // Show errors, suppress successful reads (the model already has the content)
        var str = result?.ToString() ?? "";
        return str.StartsWith("[ERROR]") ? str : "";
    }
}
