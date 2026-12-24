using Altlas.Core;
using Altlas.Core.Subagents;
using Altlas.Tools;
using Microsoft.Extensions.AI;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Tool classification (now declared by each tool through <see cref="ITool.Capabilities"/>
/// instead of a central name table) and the guard that snapshots files before they are
/// touched. File tools run without confirmation, so these tests focus on classification,
/// observer notification and reversibility.
/// </summary>
public class ToolCapabilityTests
{
    private static readonly IReadOnlyDictionary<string, ITool> Tools =
        ToolRegistry.CreateTools(Path.GetTempPath())
            .ToDictionary(tool => tool.Name, StringComparer.OrdinalIgnoreCase);

    [Theory]
    [InlineData("WriteFile", true)]
    [InlineData("EditFile", true)]
    [InlineData("FilePatch", true)]
    [InlineData("ExecuteCommand", true)]
    [InlineData("StartBackgroundCommand", true)]
    [InlineData("KillBackgroundCommand", true)]
    [InlineData("ReadFile", false)]
    [InlineData("Grep", false)]
    [InlineData("Glob", false)]
    [InlineData("ListDirectory", false)]
    [InlineData("WebFetch", false)]
    [InlineData("GetBackgroundCommandOutput", false)]
    [InlineData("ListBackgroundCommands", false)]
    public void Capabilities_ClassifyMutatingTools(string tool, bool expected)
    {
        Assert.Equal(expected, Tools[tool].Capabilities.IsMutating);
    }

    [Theory]
    [InlineData("WriteFile")]
    [InlineData("EditFile")]
    [InlineData("FilePatch")]
    public void Capabilities_FileToolsAreSnapshotted(string tool)
    {
        Assert.True(Tools[tool].Capabilities.MutatesFiles);
    }

    [Theory]
    [InlineData("ExecuteCommand")]
    [InlineData("StartBackgroundCommand")]
    public void Capabilities_CommandToolsAreConfirmed(string tool)
    {
        Assert.True(Tools[tool].Capabilities.RunsCommand);
    }

    [Theory]
    [InlineData("TodoWrite")]
    [InlineData("TodoList")]
    public void Capabilities_TodoToolsAreMarked(string tool)
    {
        Assert.True(Tools[tool].Capabilities.IsTodoList);
    }

    [Fact]
    public void Capabilities_ReadOnlyToolsCarryNoFlags()
    {
        Assert.False(Tools["ReadFile"].Capabilities.IsMutating);
    }
}

public class ToolGuardTests
{
    [Fact]
    public async Task Guard_NotifiesObserversAboutCalls()
    {
        var guard = new ToolGuard();
        var observer = new RecordingObserver();
        guard.AddObserver(observer);

        await guard.BeforeInvokeAsync(new FakeTool("Glob"), "**/*.cs", new AIFunctionArguments { ["pattern"] = "**/*.cs" });

        Assert.Single(observer.Calls);
        Assert.Equal("Glob", observer.Calls[0].ToolName);

        // The summary is the pattern itself, not "pattern=..."; the raw arguments remain
        // available for anything that needs them.
        Assert.Equal("**/*.cs", observer.Calls[0].ArgumentSummary);
        Assert.NotNull(observer.Calls[0].Arguments);
        Assert.Empty(observer.Results);
    }

    [Fact]
    public async Task Guard_NotifiesObserversAboutResults()
    {
        var guard = new ToolGuard();
        var observer = new RecordingObserver();
        guard.AddObserver(observer);

        await guard.BeforeInvokeAsync(new FakeTool("Glob"), "*", new AIFunctionArguments { ["pattern"] = "*" });
        guard.AfterInvoke("Glob", "a.cs", "a.cs", TimeSpan.FromMilliseconds(5), ToolOutcome.Success);

        Assert.Single(observer.Results);
        Assert.Equal(ToolOutcome.Success, observer.Results[0].Outcome);
        Assert.Equal("a.cs", observer.Results[0].RawResult);
    }

    [Fact]
    public async Task Guard_SnapshotsFilesBeforeMutation()
    {
        using var directory = TempDirectory.Create();
        var path = System.IO.Path.Combine(directory.Path, "target.txt");
        await File.WriteAllTextAsync(path, "original");

        var snapshots = new FileSnapshotStore();
        var guard = new ToolGuard(snapshots, pathResolver: _ => path);

        await guard.BeforeInvokeAsync(
            new FakeTool("WriteFile", new ToolCapabilities { MutatesFiles = true }),
            "target.txt",
            new AIFunctionArguments { ["path"] = "target.txt", ["content"] = "changed" });

        Assert.True(snapshots.CanUndo);
        Assert.Single(snapshots.UndoableFiles);

        var restored = snapshots.UndoLastTurn();
        Assert.Single(restored);
        Assert.Equal("original", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Guard_SnapshotsOnlyToolsWithAPath()
    {
        var snapshots = new FileSnapshotStore();
        var guard = new ToolGuard(snapshots);

        await guard.BeforeInvokeAsync(new FakeTool("Glob"), "*", new AIFunctionArguments { ["pattern"] = "*" });

        Assert.False(snapshots.CanUndo);
    }

    [Fact]
    public void Guard_NotifiesObserversWithAScannableSummary()
    {
        // The whole point of the display change: a file tool reports the path, and the
        // payload it is about to write is replaced by a size hint instead of a truncated
        // fragment.
        var summary = new WriteFileTool("").FormatCall(new ToolCallArguments(new Dictionary<string, object?>
        {
            ["path"] = "src/a.cs",
            ["content"] = string.Join('\n', Enumerable.Range(0, 54).Select(i => $"line {i}")),
        }));

        Assert.Equal("src/a.cs (54 lines)", summary);
        Assert.DoesNotContain("line 0", summary);
        Assert.DoesNotContain("{", summary);
    }

    [Fact]
    public void SummarizeResult_CollapsesNewlines()
    {
        var summary = ToolGuard.SummarizeResult("line1\nline2\nline3");

        Assert.DoesNotContain("\n", summary);
        Assert.Contains("(3 lines)", summary);
    }

    private sealed class RecordingObserver : IToolObserver
    {
        public List<ToolCallInfo> Calls { get; } = new();
        public List<ToolResultInfo> Results { get; } = new();

        public void OnCall(ToolCallInfo call) => Calls.Add(call);
        public void OnResult(ToolResultInfo result) => Results.Add(result);
    }
}

/// <summary>Creates and cleans up temporary directories for tests.</summary>
internal sealed class TempDirectory : IDisposable
{
    private TempDirectory(string path)
    {
        Path = path;
    }

    public string Path { get; }

    public static TempDirectory Create([System.Runtime.CompilerServices.CallerFilePath] string? sourceFile = null)
    {
        var name = "altlas_" + Guid.NewGuid().ToString("N")[..10];
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), name);
        System.IO.Directory.CreateDirectory(path);
        return new TempDirectory(path);
    }

    public void Dispose()
    {
        try
        {
            if (System.IO.Directory.Exists(Path))
                System.IO.Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // Best effort cleanup.
        }
    }
}
