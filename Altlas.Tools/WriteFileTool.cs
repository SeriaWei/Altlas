using Altlas.Core;

namespace Altlas.Tools;

/// <summary>
/// Writes content to a file, creating directories as needed.
/// </summary>
public sealed class WriteFileTool : IToolFormatter
{
    private readonly string _workingDirectory;

    public WriteFileTool(string workingDirectory)
    {
        _workingDirectory = workingDirectory;
    }

    public Task<string> Write(string path, string content)
    {
        var fullPath = Path.IsPathRooted(path)
            ? path
            : Path.Combine(_workingDirectory, path);

        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        File.WriteAllText(fullPath, content);
        return Task.FromResult($"[OK] Written {content.Length} chars to {fullPath}");
    }

    /// <inheritdoc/>
    public string FormatResult(object? result)
    {
        // Show errors, suppress successful writes
        var str = result?.ToString() ?? "";
        return str.StartsWith("[ERROR]") ? str : "";
    }
}
