using Altlas.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Heuristic command sandbox: flagged commands only ask for confirmation; safe commands
/// in the working directory pass untouched.
/// </summary>
public class CommandSafetyTests : IDisposable
{
    private readonly string _workspace;
    private readonly string _outside;

    public CommandSafetyTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "altlas_sandbox_" + Guid.NewGuid().ToString("N")[..8]);
        _workspace = Path.Combine(root, "workspace");
        _outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path.GetDirectoryName(_workspace)!, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static string Quote(string path) => "\"" + path + "\"";

    // ------------------------------------------------------------- deletions

    [Fact]
    public void RemoveItem_OutsideWorkspace_RequiresConfirmation()
    {
        var target = Path.Combine(_outside, "notes.txt");
        var result = CommandSafetyAnalyzer.Analyze($"Remove-Item {Quote(target)} -Recurse", _workspace);

        Assert.True(result.RequiresConfirmation);
        Assert.Contains(result.Reasons, r => r.Contains(target, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RemoveItem_InsideWorkspace_IsAllowed()
    {
        var target = Path.Combine(_workspace, "notes.txt");
        var result = CommandSafetyAnalyzer.Analyze($"Remove-Item {Quote(target)} -Recurse", _workspace);

        Assert.False(result.RequiresConfirmation);
    }

    [Fact]
    public void RemoveItem_RelativeInsideWorkspace_IsAllowed()
    {
        var result = CommandSafetyAnalyzer.Analyze("Remove-Item file.txt -Force", _workspace);

        Assert.False(result.RequiresConfirmation);
    }

    [Fact]
    public void RemoveItem_WildcardInsideWorkspace_IsAllowed()
    {
        var pattern = Path.Combine(_workspace, "*.log");
        var result = CommandSafetyAnalyzer.Analyze($"Remove-Item {Quote(pattern)} -Recurse", _workspace);

        Assert.False(result.RequiresConfirmation);
    }

    [Fact]
    public void RemoveItem_WildcardOutsideWorkspace_RequiresConfirmation()
    {
        var pattern = Path.Combine(_outside, "*.log");
        var result = CommandSafetyAnalyzer.Analyze($"Remove-Item {Quote(pattern)} -Recurse", _workspace);

        Assert.True(result.RequiresConfirmation);
    }

    [Fact]
    public void PowerShellScAlias_Outside_RequiresConfirmation()
    {
        var target = Path.Combine(_outside, "data.txt");
        var result = CommandSafetyAnalyzer.Analyze($"sc {Quote(target)} -Value hi", _workspace);

        Assert.True(result.RequiresConfirmation);
    }

    [Fact]
    public void ServiceControlDelete_RequiresConfirmation()
    {
        var result = CommandSafetyAnalyzer.Analyze("sc delete SomeService", _workspace);

        Assert.True(result.RequiresConfirmation);
    }

    [Fact]
    public void RemoveItem_ParentTraversal_RequiresConfirmation()
    {
        var result = CommandSafetyAnalyzer.Analyze("Remove-Item .. -Recurse", _workspace);

        Assert.True(result.RequiresConfirmation);
    }

    [Fact]
    public void RemoveItem_UnixStyleOutside_RequiresConfirmation()
    {
        var target = Path.Combine(_outside, "notes.txt");
        var result = CommandSafetyAnalyzer.Analyze($"rm -rf {Quote(target)}", _workspace);

        Assert.True(result.RequiresConfirmation);
    }

    [Fact]
    public void RemoveItem_Home_RequiresConfirmation()
    {
        var result = CommandSafetyAnalyzer.Analyze("Remove-Item ~ -Recurse", _workspace);

        Assert.True(result.RequiresConfirmation);
    }

    [Fact]
    public void RemoveItem_EnvironmentVariable_RequiresConfirmation()
    {
        var result = CommandSafetyAnalyzer.Analyze("Remove-Item $env:USERPROFILE -Recurse", _workspace);

        Assert.True(result.RequiresConfirmation);
    }

    [Fact]
    public void RemoveItem_AssignedVariable_ResolvesAndRequiresConfirmation()
    {
        var target = Path.Combine(_outside, "notes.txt");
        var command = $"$p = {Quote(target)}\nRemove-Item $p -Recurse";

        var result = CommandSafetyAnalyzer.Analyze(command, _workspace);

        Assert.True(result.RequiresConfirmation);
        Assert.Contains(result.Reasons, r => r.Contains(target, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RemoveItem_UnresolvedVariable_RequiresConfirmation()
    {
        var result = CommandSafetyAnalyzer.Analyze("Remove-Item $target -Recurse", _workspace);

        Assert.True(result.RequiresConfirmation);
        Assert.Contains(result.Reasons, r => r.Contains("cannot be resolved"));
    }

    [Fact]
    public void ChangeDirectoryOutside_ThenRelativeDelete_RequiresConfirmation()
    {
        var command = $"cd {Quote(_outside)}; Remove-Item file.txt -Recurse";

        var result = CommandSafetyAnalyzer.Analyze(command, _workspace);

        Assert.True(result.RequiresConfirmation);
    }

    [Fact]
    public void ChangeDirectoryInside_ThenRelativeDelete_IsAllowed()
    {
        var sub = Path.Combine(_workspace, "sub");
        Directory.CreateDirectory(sub);
        var command = $"cd {Quote(sub)}; Remove-Item file.txt -Recurse";

        var result = CommandSafetyAnalyzer.Analyze(command, _workspace);

        Assert.False(result.RequiresConfirmation);
    }

    // ------------------------------------------------------------- writes

    [Fact]
    public void SetContent_Outside_RequiresConfirmation()
    {
        var target = Path.Combine(_outside, "config.json");
        var result = CommandSafetyAnalyzer.Analyze($"Set-Content {Quote(target)} -Value hello", _workspace);

        Assert.True(result.RequiresConfirmation);
    }

    [Fact]
    public void SetContent_Inside_IsAllowed()
    {
        var target = Path.Combine(_workspace, "config.json");
        var result = CommandSafetyAnalyzer.Analyze($"Set-Content {Quote(target)} -Value hello", _workspace);

        Assert.False(result.RequiresConfirmation);
    }

    [Fact]
    public void Redirect_Outside_RequiresConfirmation()
    {
        var target = Path.Combine(_outside, "output.txt");
        var result = CommandSafetyAnalyzer.Analyze($"echo hello > {Quote(target)}", _workspace);

        Assert.True(result.RequiresConfirmation);
    }

    [Fact]
    public void CopyItem_OutsideSourceToInside_IsAllowed()
    {
        var source = Path.Combine(_outside, "source.txt");
        var dest = Path.Combine(_workspace, "dest.txt");
        var result = CommandSafetyAnalyzer.Analyze($"Copy-Item {Quote(source)} {Quote(dest)}", _workspace);

        Assert.False(result.RequiresConfirmation);
    }

    [Fact]
    public void CopyItem_InsideSourceToOutside_RequiresConfirmation()
    {
        var source = Path.Combine(_workspace, "source.txt");
        var dest = Path.Combine(_outside, "dest.txt");
        var result = CommandSafetyAnalyzer.Analyze($"Copy-Item {Quote(source)} {Quote(dest)}", _workspace);

        Assert.True(result.RequiresConfirmation);
    }

    [Fact]
    public void MoveItem_FromOutside_RequiresConfirmation()
    {
        var source = Path.Combine(_outside, "source.txt");
        var dest = Path.Combine(_workspace, "dest.txt");
        var result = CommandSafetyAnalyzer.Analyze($"Move-Item {Quote(source)} {Quote(dest)}", _workspace);

        Assert.True(result.RequiresConfirmation);
    }

    [Fact]
    public void GetContent_Outside_IsAllowed()
    {
        var target = Path.Combine(_outside, "notes.txt");
        var result = CommandSafetyAnalyzer.Analyze($"Get-Content {Quote(target)}", _workspace);

        Assert.False(result.RequiresConfirmation);
    }

    // ---------------------------------------------------------- indirection

    [Fact]
    public void CmdNestedCommand_Outside_RequiresConfirmation()
    {
        var target = Path.Combine(_outside, "notes.txt");
        var result = CommandSafetyAnalyzer.Analyze($"cmd /c del {Quote(target)}", _workspace);

        Assert.True(result.RequiresConfirmation);
    }

    [Fact]
    public void BashNestedCommand_Outside_RequiresConfirmation()
    {
        var target = Path.Combine(_outside, "notes.txt");
        var result = CommandSafetyAnalyzer.Analyze($"bash -c \"rm -rf {target}\"", _workspace);

        Assert.True(result.RequiresConfirmation);
    }

    [Fact]
    public void PipelineFromOutsideIntoDelete_RequiresConfirmation()
    {
        var command = $"Get-ChildItem {Quote(_outside)} | Remove-Item -Recurse";

        var result = CommandSafetyAnalyzer.Analyze(command, _workspace);

        Assert.True(result.RequiresConfirmation);
    }

    [Fact]
    public void ScriptBlockDelete_UnresolvedTarget_RequiresConfirmation()
    {
        var command = $"Get-ChildItem {Quote(_outside)} | ForEach-Object {{ Remove-Item $_.FullName -Recurse }}";

        var result = CommandSafetyAnalyzer.Analyze(command, _workspace);

        Assert.True(result.RequiresConfirmation);
    }

    [Fact]
    public void FormatCommand_RequiresConfirmation()
    {
        var result = CommandSafetyAnalyzer.Analyze("format C:", _workspace);

        Assert.True(result.RequiresConfirmation);
    }

    [Fact]
    public void RegistryWrite_RequiresConfirmation()
    {
        var result = CommandSafetyAnalyzer.Analyze("reg delete HKCU\\Software\\Foo /f", _workspace);

        Assert.True(result.RequiresConfirmation);
    }

    [Fact]
    public void GitClean_InOutsideDirectory_RequiresConfirmation()
    {
        var result = CommandSafetyAnalyzer.Analyze($"git -C {Quote(_outside)} clean -fdx", _workspace);

        Assert.True(result.RequiresConfirmation);
    }

    [Fact]
    public void GitStatus_InOutsideDirectory_IsAllowed()
    {
        var result = CommandSafetyAnalyzer.Analyze($"git -C {Quote(_outside)} status", _workspace);

        Assert.False(result.RequiresConfirmation);
    }

    [Fact]
    public void NormalBuildCommand_IsAllowed()
    {
        Assert.False(CommandSafetyAnalyzer.Analyze("dotnet build", _workspace).RequiresConfirmation);
        Assert.False(CommandSafetyAnalyzer.Analyze("git status", _workspace).RequiresConfirmation);
        Assert.False(CommandSafetyAnalyzer.Analyze("echo hello", _workspace).RequiresConfirmation);
    }

    [Fact]
    public void BaseWorkspace_IsAlsoAllowed()
    {
        var baseDir = Path.Combine(_workspace, "base");
        Directory.CreateDirectory(baseDir);
        var command = $"Set-Content {Quote(Path.Combine(baseDir, "a.txt"))} -Value hi";
        // When CurrentDirectory is inside BaseWorkspace both are writable.
        var result = CommandSafetyAnalyzer.Analyze(command, _workspace, baseDir);

        Assert.False(result.RequiresConfirmation);
    }
}

/// <summary>
/// The tool guard integration: flagged commands pause for approval, denied commands never
/// reach the tool, and a missing approval prompt fails closed.
/// </summary>
public class CommandApprovalGuardTests : IDisposable
{
    private readonly string _root;
    private readonly string _workspace;
    private readonly string _outside;

    public CommandApprovalGuardTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "altlas_approval_" + Guid.NewGuid().ToString("N")[..8]);
        _workspace = Path.Combine(_root, "workspace");
        _outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class FakeApproval : ICommandApproval
    {
        private readonly CommandApprovalResult _result;
        public FakeApproval(CommandApprovalResult result) => _result = result;

        public CommandApprovalRequest? Request { get; private set; }
        public int Calls { get; private set; }

        public Task<CommandApprovalResult> RequestAsync(CommandApprovalRequest request, CancellationToken ct = default)
        {
            Calls++;
            Request = request;
            return Task.FromResult(_result);
        }
    }

    private string OutsideDeleteCommand()
    {
        var target = Path.Combine(_outside, "notes.txt");
        return $"Remove-Item \"{target}\" -Recurse";
    }

    [Fact]
    public async Task Guard_FlaggedCommand_Denied_ReturnsErrorWithoutRunning()
    {
        var approval = new FakeApproval(CommandApprovalResult.Deny("The user denied the command."));
        var workspace = new WorkspaceContext(_workspace);
        var guard = new ToolGuard(workspace: workspace, commandApproval: approval);

        var denied = await guard.BeforeInvokeAsync(
            new FakeTool("ExecuteCommand", new ToolCapabilities { RunsCommand = true }),
            OutsideDeleteCommand(),
            new AIFunctionArguments { ["command"] = OutsideDeleteCommand() });

        Assert.NotNull(denied);
        Assert.StartsWith("[ERROR]", denied);
        Assert.Contains("outside the working directory", denied);
        Assert.Equal(1, approval.Calls);
        Assert.NotNull(approval.Request);
        Assert.Contains("ExecuteCommand", approval.Request!.ToolName);
    }

    [Fact]
    public async Task Guard_FlaggedCommand_Approved_Proceeds()
    {
        var approval = new FakeApproval(CommandApprovalResult.Allow);
        var workspace = new WorkspaceContext(_workspace);
        var guard = new ToolGuard(workspace: workspace, commandApproval: approval);

        var denied = await guard.BeforeInvokeAsync(
            new FakeTool("ExecuteCommand", new ToolCapabilities { RunsCommand = true }),
            OutsideDeleteCommand(),
            new AIFunctionArguments { ["command"] = OutsideDeleteCommand() });

        Assert.Null(denied);
        Assert.Equal(1, approval.Calls);
    }

    [Fact]
    public async Task Guard_FlaggedCommand_WithoutApprovalPrompt_FailsClosed()
    {
        var workspace = new WorkspaceContext(_workspace);
        var guard = new ToolGuard(workspace: workspace);

        var denied = await guard.BeforeInvokeAsync(
            new FakeTool("ExecuteCommand", new ToolCapabilities { RunsCommand = true }),
            OutsideDeleteCommand(),
            new AIFunctionArguments { ["command"] = OutsideDeleteCommand() });

        Assert.NotNull(denied);
        Assert.Contains("not approved", denied);
    }

    [Fact]
    public async Task Guard_BackgroundCommand_AlsoAsks()
    {
        var approval = new FakeApproval(CommandApprovalResult.Deny("The user denied the command."));
        var workspace = new WorkspaceContext(_workspace);
        var guard = new ToolGuard(workspace: workspace, commandApproval: approval);

        var denied = await guard.BeforeInvokeAsync(
            new FakeTool("StartBackgroundCommand", new ToolCapabilities { RunsCommand = true }),
            OutsideDeleteCommand(),
            new AIFunctionArguments { ["command"] = OutsideDeleteCommand() });

        Assert.NotNull(denied);
        Assert.Equal(1, approval.Calls);
    }

    [Fact]
    public async Task Guard_SafeCommand_DoesNotAsk()
    {
        var approval = new FakeApproval(CommandApprovalResult.Deny());
        var workspace = new WorkspaceContext(_workspace);
        var guard = new ToolGuard(workspace: workspace, commandApproval: approval);

        var denied = await guard.BeforeInvokeAsync(
            new FakeTool("ExecuteCommand", new ToolCapabilities { RunsCommand = true }),
            "dotnet build",
            new AIFunctionArguments { ["command"] = "dotnet build" });

        Assert.Null(denied);
        Assert.Equal(0, approval.Calls);
    }

    [Fact]
    public async Task ToolCallLogger_DeniedCommand_DoesNotInvokeTheTool()
    {
        var approval = new FakeApproval(CommandApprovalResult.Deny("The user denied the command."));
        var workspace = new WorkspaceContext(_workspace);
        var guard = new ToolGuard(workspace: workspace, commandApproval: approval);

        var invoked = false;
        var inner = AIFunctionFactory.Create((string command) =>
        {
            invoked = true;
            return "ran";
        }, "ExecuteCommand");

        var logger = new ToolCallLogger(new FunctionTool(inner, new ToolCapabilities { RunsCommand = true }), guard: guard);
        var result = await logger.InvokeAsync(new AIFunctionArguments { ["command"] = OutsideDeleteCommand() });

        Assert.False(invoked);
        var text = Assert.IsType<string>(result);
        Assert.Contains("[ERROR]", text);
        Assert.Contains("not approved", text);
    }

    [Fact]
    public async Task ToolCallLogger_ApprovedCommand_InvokesTheTool()
    {
        var approval = new FakeApproval(CommandApprovalResult.Allow);
        var workspace = new WorkspaceContext(_workspace);
        var guard = new ToolGuard(workspace: workspace, commandApproval: approval);

        var invoked = false;
        var inner = AIFunctionFactory.Create((string command) =>
        {
            invoked = true;
            return "ran";
        }, "ExecuteCommand");

        var logger = new ToolCallLogger(new FunctionTool(inner, new ToolCapabilities { RunsCommand = true }), guard: guard);
        var result = await logger.InvokeAsync(new AIFunctionArguments { ["command"] = OutsideDeleteCommand() });

        Assert.True(invoked);
        Assert.Equal("ran", result?.ToString());
    }
}
