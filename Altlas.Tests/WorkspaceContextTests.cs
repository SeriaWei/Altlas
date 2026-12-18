using Altlas.Core;
using Altlas.Tools;
using Xunit;

namespace Altlas.Tests;

public class WorkspaceContextTests
{
    [Fact]
    public void Constructor_StartsInBaseWorkspace()
    {
        using var directory = TempDirectory.Create();
        var workspace = new WorkspaceContext(directory.Path);

        Assert.Equal(Path.GetFullPath(directory.Path), workspace.BaseWorkspace);
        Assert.Equal(workspace.BaseWorkspace, workspace.CurrentDirectory);
    }

    [Fact]
    public void Resolve_CombinesRelativePathsWithCurrentDirectory()
    {
        using var directory = TempDirectory.Create();
        var workspace = new WorkspaceContext(directory.Path);

        Assert.Equal(
            Path.Combine(workspace.BaseWorkspace, "src", "a.cs"),
            workspace.Resolve(Path.Combine("src", "a.cs")));
    }

    [Fact]
    public void TrySet_SwitchesCurrentDirectoryButKeepsBase()
    {
        using var root = TempDirectory.Create();
        var nested = Directory.CreateDirectory(Path.Combine(root.Path, "worktree")).FullName;
        var workspace = new WorkspaceContext(root.Path);

        Assert.True(workspace.TrySet(nested, out var error));
        Assert.Null(error);
        Assert.Equal(Path.GetFullPath(nested), workspace.CurrentDirectory);
        Assert.Equal(Path.GetFullPath(root.Path), workspace.BaseWorkspace);
    }

    [Fact]
    public void TrySet_MissingDirectory_FailsAndLeavesCurrent()
    {
        using var directory = TempDirectory.Create();
        var workspace = new WorkspaceContext(directory.Path);
        var missing = Path.Combine(directory.Path, "missing");

        Assert.False(workspace.TrySet(missing, out var error));
        Assert.NotNull(error);
        Assert.Equal(workspace.BaseWorkspace, workspace.CurrentDirectory);
    }

    [Fact]
    public void TrySet_EmptyPath_Fails()
    {
        using var directory = TempDirectory.Create();
        var workspace = new WorkspaceContext(directory.Path);

        Assert.False(workspace.TrySet("  ", out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public async Task FileTool_FollowsTheSwitchedDirectory()
    {
        using var root = TempDirectory.Create();
        var worktree = Directory.CreateDirectory(Path.Combine(root.Path, "b")).FullName;
        var workspace = new WorkspaceContext(root.Path);
        var tool = new WriteFileTool(workspace);

        await tool.Write("first.txt", "in base");
        Assert.True(File.Exists(Path.Combine(root.Path, "first.txt")));

        Assert.True(workspace.TrySet(worktree, out _));

        await tool.Write("second.txt", "in worktree");
        Assert.True(File.Exists(Path.Combine(worktree, "second.txt")));
        Assert.False(File.Exists(Path.Combine(root.Path, "second.txt")));

        var read = await new ReadFileTool(workspace).Read("second.txt");
        Assert.Contains("in worktree", read);
    }

    [Fact]
    public async Task SwitchTool_MovesToolsAndInvokesCallback()
    {
        using var root = TempDirectory.Create();
        var worktree = Directory.CreateDirectory(Path.Combine(root.Path, "worktree")).FullName;
        var workspace = new WorkspaceContext(root.Path);
        string? notified = null;
        var tool = new SwitchWorkingDirectoryTool(workspace, dir => notified = dir);

        var result = await tool.Switch(worktree);

        Assert.StartsWith("[OK]", result);
        Assert.Equal(Path.GetFullPath(worktree), workspace.CurrentDirectory);
        Assert.Equal(Path.GetFullPath(worktree), notified);
    }

    [Fact]
    public async Task SwitchTool_MissingDirectory_ReturnsErrorAndKeepsCurrent()
    {
        using var root = TempDirectory.Create();
        var workspace = new WorkspaceContext(root.Path);
        var tool = new SwitchWorkingDirectoryTool(workspace);

        var result = await tool.Switch(Path.Combine(root.Path, "missing"));

        Assert.StartsWith("[ERROR]", result);
        Assert.Equal(workspace.BaseWorkspace, workspace.CurrentDirectory);
    }

    [Fact]
    public void IsWithinBase_DetectsOutsideDirectories()
    {
        using var root = TempDirectory.Create();
        var inside = Directory.CreateDirectory(Path.Combine(root.Path, "sub")).FullName;
        var workspace = new WorkspaceContext(root.Path);

        Assert.True(workspace.IsWithinBase(root.Path));
        Assert.True(workspace.IsWithinBase(inside));
        Assert.False(workspace.IsWithinBase(Path.Combine(root.Path, "..")));
    }
}
