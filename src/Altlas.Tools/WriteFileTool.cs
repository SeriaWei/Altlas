using System.ComponentModel;
using Altlas.Core;
using Altlas.Core.Logging;

namespace Altlas.Tools;

/// <summary>
/// Writes content to a file, creating directories as needed.
/// </summary>
public sealed class WriteFileTool : ToolBase
{
    private readonly WorkspaceContext _workspace;

    public WriteFileTool(WorkspaceContext workspace) : base("WriteFile", nameof(Write))
    {
        _workspace = workspace;
    }

    public WriteFileTool(string workingDirectory) : this(new WorkspaceContext(workingDirectory)) { }

    public override ToolCapabilities Capabilities { get; } = new() { MutatesFiles = true };

    [Description("Write a file, creating parent directories as needed.")]
    public Task<string> Write(
        [Description("File path, relative to the working directory or absolute.")] string path,
        [Description("Full file contents; existing content is replaced.")] string content)
    {
        var fullPath = _workspace.Resolve(path);

        if (_workspace.FileReads?.CheckCanModify(fullPath) is { } blocked)
            return Task.FromResult(blocked);

        try
        {
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            // An existing file keeps its encoding; a new one is UTF-8 without a BOM.
            FileEncoding.WriteAllText(fullPath, content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // File-system failures must come back as tool errors: an unhandled
            // exception would crash the whole agent run instead of letting the
            // model see the problem and retry.
            Log.Error("file", $"Failed to write {fullPath} ({content.Length} chars)", ex);
            return Task.FromResult($"[ERROR] Failed to write {fullPath}: {ex.Message}");
        }

        _workspace.FileReads?.Record(fullPath);
        Log.Info("file", $"Wrote {content.Length} chars to {fullPath}");
        return Task.FromResult($"[OK] Written {content.Length} chars to {fullPath}");
    }

    /// <inheritdoc/>
    public override ToolProgressSpec? Progress { get; } = new("path", "content");

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args) =>
        args.Path("path", _workspace.CurrentDirectory) is { } path
            ? ToolDisplay.Join(path, args.SizeHint("content"))
            : ToolDisplay.Generic(args);

    /// <inheritdoc/>
    public override string FormatResult(object? result)
    {
        // Show errors, suppress successful writes
        var str = result?.ToString() ?? "";
        return str.StartsWith("[ERROR]") ? str : "";
    }
}
