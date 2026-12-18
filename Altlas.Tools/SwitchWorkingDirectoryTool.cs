using System.ComponentModel;
using Altlas.Core;
using Altlas.Core.Logging;

namespace Altlas.Tools;

/// <summary>
/// Lets the model move the tools into another directory, for example a git worktree it
/// just created. Sessions keep saving under the base workspace; only the directory the
/// file and shell tools resolve relative paths against changes.
/// </summary>
public sealed class SwitchWorkingDirectoryTool : ToolBase
{
    private readonly WorkspaceContext _workspace;
    private readonly Action<string>? _onChanged;

    public SwitchWorkingDirectoryTool(WorkspaceContext workspace, Action<string>? onChanged = null)
        : base("SwitchWorkingDirectory", nameof(Switch))
    {
        _workspace = workspace;
        _onChanged = onChanged;
    }

    [Description("Switch the directory that file and shell tools operate in. Use this after creating a git worktree (or when the task should be done in another folder): relative paths, commands, and searches then run inside the new directory. The session itself keeps living under the original base workspace, so it can be resumed later even after the directory is removed.")]
    public Task<string> Switch(
        [Description("Directory to switch to: absolute, or relative to the current working directory.")] string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Task.FromResult("[ERROR] Directory path is empty.");

        if (!_workspace.TrySet(path, out var error))
            return Task.FromResult($"[ERROR] {error}");

        var current = _workspace.CurrentDirectory;
        Log.Info("workspace", $"Agent switched the working directory to '{current}'");

        try
        {
            _onChanged?.Invoke(current);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            // The directory switch itself succeeded; a failed instruction reload must not
            // report the switch as failed.
            Log.Warning("workspace", $"Working directory switched but instructions could not be reloaded: {ex.Message}");
        }

        var outside = !_workspace.IsWithinBase(current);
        return Task.FromResult(
            $"[OK] Working directory switched to {current}." +
            " Relative paths and shell commands now run there." +
            (outside ? $" (outside the base workspace '{_workspace.BaseWorkspace}'; sessions still save under the base)" : ""));
    }
}
