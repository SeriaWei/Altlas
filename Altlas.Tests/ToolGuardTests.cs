using Altlas.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Tool classification and the guard that snapshots files before they are touched.
/// Tools run without confirmation, so these tests focus on classification, observer
/// notification and reversibility.
/// </summary>
public class ToolPolicyTests
{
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
    public void Policy_ClassifiesMutatingTools(string tool, bool expected)
    {
        Assert.Equal(expected, ToolPolicy.IsMutating(tool));
    }

    [Fact]
    public void Policy_ExposesTheMutatingSet()
    {
        Assert.Contains("ExecuteCommand", ToolPolicy.MutatingTools);
        Assert.Equal(6, ToolPolicy.MutatingTools.Count);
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

        await guard.BeforeInvokeAsync("Glob", new AIFunctionArguments { ["pattern"] = "**/*.cs" });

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

        await guard.BeforeInvokeAsync("Glob", new AIFunctionArguments { ["pattern"] = "*" });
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
            "WriteFile",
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

        await guard.BeforeInvokeAsync("Glob", new AIFunctionArguments { ["pattern"] = "*" });

        Assert.False(snapshots.CanUndo);
    }

    [Fact]
    public void Guard_NotifiesObserversWithAScannableSummary()
    {
        // The whole point of the display change: a file tool reports the path, and the
        // payload it is about to write is replaced by a size hint instead of a truncated
        // fragment.
        var summary = ToolCallDisplay.Summarize("WriteFile", new Dictionary<string, object?>
        {
            ["path"] = "src/a.cs",
            ["content"] = string.Join('\n', Enumerable.Range(0, 54).Select(i => $"line {i}")),
        });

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

/// <summary>
/// Pins the one-line summary shown for each built-in tool. These strings are the console,
/// the GUI, and the session transcript's entire view of a tool call, so the shape is worth
/// locking down rather than leaving to chance.
/// </summary>
public class ToolCallDisplayTests
{
    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] entries) =>
        entries.ToDictionary(e => e.Key, e => e.Value);

    [Fact]
    public void WriteFile_ShowsPathAndSize()
    {
        var summary = ToolCallDisplay.Summarize("WriteFile", Args(
            ("path", "src/a.cs"),
            ("content", "one\ntwo\nthree")));

        Assert.Equal("src/a.cs (3 lines)", summary);
    }

    [Fact]
    public void WriteFile_SingleShortLine_HasNoSizeNoise()
    {
        var summary = ToolCallDisplay.Summarize("WriteFile", Args(
            ("path", "a.txt"),
            ("content", "hi")));

        Assert.Equal("a.txt", summary);
    }

    [Theory]
    [InlineData(@"D:\proj\src\a.cs", @"D:\proj", @"src/a.cs")]
    [InlineData(@"./src/a.cs", @"D:\proj", @"src/a.cs")]
    [InlineData("src/a.cs", @"D:\other", @"src/a.cs")]
    public void Path_IsRelativeToTheWorkingDirectory(string path, string workingDirectory, string expected)
    {
        var summary = ToolCallDisplay.Summarize(
            "WriteFile",
            Args(("path", path), ("content", "x")),
            workingDirectory);

        Assert.StartsWith(expected, summary);
    }

    [Fact]
    public void ReadFile_DropsDefaultOffsetAndLimit()
    {
        var summary = ToolCallDisplay.Summarize("ReadFile", Args(
            ("path", "src/a.cs"),
            ("offset", 1),
            ("limit", -1)));

        Assert.Equal("src/a.cs", summary);
    }

    [Fact]
    public void ReadFile_NonDefaultRange_IsShown()
    {
        var summary = ToolCallDisplay.Summarize("ReadFile", Args(
            ("path", "src/a.cs"),
            ("offset", 100),
            ("limit", 50)));

        Assert.Equal("src/a.cs:100-149", summary);
    }

    [Fact]
    public void EditFile_ShowsOnlyThePath()
    {
        var summary = ToolCallDisplay.Summarize("EditFile", Args(
            ("path", "src/a.cs"),
            ("oldString", "var x = 1;"),
            ("newString", "var x = 2;"),
            ("replaceAll", false)));

        Assert.Equal("src/a.cs", summary);
    }

    [Fact]
    public void EditFile_ReplaceAll_IsFlagged()
    {
        var summary = ToolCallDisplay.Summarize("EditFile", Args(
            ("path", "src/a.cs"),
            ("oldString", "x"),
            ("newString", "y"),
            ("replaceAll", true)));

        Assert.Equal("src/a.cs (all)", summary);
    }

    [Fact]
    public void FilePatch_ShowsPathAndLineRange()
    {
        var summary = ToolCallDisplay.Summarize("FilePatch", Args(
            ("path", "src/a.cs"),
            ("startLine", 12),
            ("endLine", 45),
            ("newContent", "replacement")));

        Assert.Equal("src/a.cs:12-45", summary);
    }

    [Fact]
    public void ExecuteCommand_ShowsTheCommandAndDropsTheTimeout()
    {
        var summary = ToolCallDisplay.Summarize("ExecuteCommand", Args(
            ("command", "dotnet build"),
            ("timeoutSeconds", 60)));

        Assert.Equal("dotnet build", summary);
    }

    [Fact]
    public void ExecuteCommand_LongCommand_IsClippedToOneLine()
    {
        var command = string.Join(' ', Enumerable.Range(0, 80).Select(i => $"arg{i}"));
        var summary = ToolCallDisplay.Summarize("ExecuteCommand", Args(("command", command)));

        Assert.True(summary.Length <= 61, summary);
        Assert.EndsWith("…", summary);
        Assert.DoesNotContain("\n", summary);
    }

    [Fact]
    public void MultilineCommand_CollapsesToASingleLine()
    {
        var summary = ToolCallDisplay.Summarize("ExecuteCommand", Args(
            ("command", "dotnet build\n--nologo\n  -v q")));

        Assert.Equal("dotnet build --nologo -v q", summary);
    }

    [Theory]
    [InlineData("GetBackgroundCommandOutput")]
    [InlineData("KillBackgroundCommand")]
    public void BackgroundById_ShowsOnlyTheId(string tool)
    {
        var summary = ToolCallDisplay.Summarize(tool, Args(
            ("id", "cmd-001"),
            ("tail", 0),
            ("waitSeconds", 0)));

        Assert.Equal("cmd-001", summary);
    }

    [Fact]
    public void Grep_ShowsPatternAndNonDefaultScope()
    {
        var summary = ToolCallDisplay.Summarize("Grep", Args(
            ("pattern", "Token"),
            ("path", "src"),
            ("include", "*.cs"),
            ("maxResults", 50),
            ("ignoreCase", false),
            ("context", 0),
            ("filesOnly", false),
            ("showLineNumbers", true)));

        Assert.Equal("Token (src/, *.cs)", summary);
    }

    [Fact]
    public void Grep_DefaultScope_IsOmitted()
    {
        var summary = ToolCallDisplay.Summarize("Grep", Args(
            ("pattern", "Token"),
            ("path", "."),
            ("include", "*")));

        Assert.Equal("Token", summary);
    }

    [Fact]
    public void Glob_ShowsPatternOnly()
    {
        var summary = ToolCallDisplay.Summarize("Glob", Args(
            ("pattern", "*.cs"),
            ("path", "src"),
            ("maxResults", 50),
            ("ignoreCase", true)));

        Assert.Equal("*.cs (src/)", summary);
    }

    [Fact]
    public void ListDirectory_CurrentDirectory_AddsNothing()
    {
        var summary = ToolCallDisplay.Summarize("ListDirectory", Args(
            ("path", "."),
            ("includeHidden", false),
            ("maxEntries", 200)));

        Assert.Equal(string.Empty, summary);
    }

    [Fact]
    public void ListDirectory_ShowsTheDirectory()
    {
        var summary = ToolCallDisplay.Summarize("ListDirectory", Args(("path", "src")));

        Assert.Equal("src", summary);
    }

    [Fact]
    public void StartSubagent_ShowsTheTaskAndTags()
    {
        var summary = ToolCallDisplay.Summarize("StartSubagent", Args(
            ("task", "Refactor the parser\nso it handles escapes."),
            ("agent", "reviewer"),
            ("model", "openai:gpt-4o")));

        Assert.Equal("Refactor the parser so it handles escapes. [reviewer|openai:gpt-4o]", summary);
    }

    [Fact]
    public void StartSubagent_LongTask_IsClippedButKeepsTheTags()
    {
        var summary = ToolCallDisplay.Summarize("StartSubagent", Args(
            ("task", new string('t', 500)),
            ("agent", "reviewer")));

        // The task is a preview, but the tags are what tells you which subagent runs, so
        // they survive the clip.
        Assert.EndsWith(" [reviewer]", summary);
        Assert.StartsWith("tttt", summary);
    }

    [Theory]
    [InlineData("CancelSubagent")]
    [InlineData("MessageSubagent")]
    [InlineData("ResumeSubagent")]
    public void SubagentById_ShowsOnlyTheId(string tool)
    {
        var summary = ToolCallDisplay.Summarize(tool, Args(
            ("id", "sub_1"),
            ("message", "please also check the tests")));

        Assert.Equal("sub_1", summary);
    }

    [Fact]
    public void NotifyParent_ShowsASnipperOfTheMessage()
    {
        var summary = ToolCallDisplay.Summarize("NotifyParent", Args(
            ("message", "Which of these two options should I take?")));

        Assert.Equal("Which of these two options should I take?", summary);
    }

    [Fact]
    public void ArgumentlessTools_ShowNothing()
    {
        Assert.Equal(string.Empty, ToolCallDisplay.Summarize("ListSubagents", null));
        Assert.Equal(string.Empty, ToolCallDisplay.Summarize("CleanupBackgroundCommands", new Dictionary<string, object?>()));
    }

    [Fact]
    public void UnknownTool_FallsBackToKeyValuesWithoutThePayload()
    {
        var summary = ToolCallDisplay.Summarize("FutureTool", Args(
            ("target", "src/a.cs"),
            ("content", "a large payload that should not be shown"),
            ("dryRun", false),
            ("verbose", true)));

        Assert.Equal("target=src/a.cs, verbose=True", summary);
        Assert.DoesNotContain("payload", summary);
    }

    [Fact]
    public void UnknownTool_WithOnlyPayloadArguments_SaysNothingRatherThanNothingUseful()
    {
        var summary = ToolCallDisplay.Summarize("FutureTool", Args(("content", "just a payload")));

        Assert.Equal(string.Empty, summary);
    }

    [Fact]
    public void HugePayload_IsNeverFullyScanned()
    {
        // A megabyte of content must not end up in a console line, and counting its lines
        // must not allocate a string per line.
        var summary = ToolCallDisplay.Summarize("WriteFile", Args(
            ("path", "big.txt"),
            ("content", new string('x', 1_000_000))));

        Assert.Equal("big.txt (1 MB)", summary);
    }

    [Fact]
    public void LargeSingleLineContent_ReportsASizeNotAnExactCount()
    {
        var summary = ToolCallDisplay.Summarize("WriteFile", Args(
            ("path", "big.txt"),
            ("content", new string('x', 2_500_000))));

        Assert.Equal("big.txt (2.5 MB)", summary);
    }
}
/// <summary>Creates and cleans up temporary directories for tests.</summary>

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