using Altlas.Core;
using Altlas.Core.Subagents;
using Altlas.Tools;
using Microsoft.Extensions.AI;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Pins the one-line summary shown for each built-in tool. These strings are the console,
/// the GUI, and the session transcript's entire view of a tool call, so the shape is worth
/// locking down rather than leaving to chance.
/// </summary>
public class ToolFormattingTests
{
    private static ToolCallArguments Args(params (string Key, object? Value)[] entries) =>
        new(entries.ToDictionary(e => e.Key, e => e.Value));

    private static SubagentManager NewSubagentManager() =>
        new(new SubagentRunner((_, _) => Task.FromResult(
            new SubagentRunOutcome("ok", 1, 0, TimeSpan.Zero, false))));

    private static SubagentDefinition Def() => new()
    {
        Name = "test",
        Description = "test agent",
    };

    [Fact]
    public void WriteFile_ShowsPathAndSize()
    {
        var summary = new WriteFileTool("").FormatCall(Args(
            ("path", "src/a.cs"),
            ("content", "one\ntwo\nthree")));

        Assert.Equal("src/a.cs (3 lines)", summary);
    }

    [Fact]
    public void WriteFile_SingleShortLine_HasNoSizeNoise()
    {
        var summary = new WriteFileTool("").FormatCall(Args(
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
        var summary = new WriteFileTool(workingDirectory).FormatCall(
            Args(("path", path), ("content", "x")));

        Assert.StartsWith(expected, summary);
    }

    [Fact]
    public void ReadFile_DropsDefaultOffsetAndLimit()
    {
        var summary = new ReadFileTool("").FormatCall(Args(
            ("path", "src/a.cs"),
            ("offset", 1),
            ("limit", -1)));

        Assert.Equal("src/a.cs", summary);
    }

    [Fact]
    public void ReadFile_NonDefaultRange_IsShown()
    {
        var summary = new ReadFileTool("").FormatCall(Args(
            ("path", "src/a.cs"),
            ("offset", 100),
            ("limit", 50)));

        Assert.Equal("src/a.cs:100-149", summary);
    }

    [Fact]
    public void EditFile_ShowsOnlyThePath()
    {
        var summary = new EditFileTool("").FormatCall(Args(
            ("path", "src/a.cs"),
            ("oldString", "var x = 1;"),
            ("newString", "var x = 2;"),
            ("replaceAll", false)));

        Assert.Equal("src/a.cs", summary);
    }

    [Fact]
    public void EditFile_ReplaceAll_IsFlagged()
    {
        var summary = new EditFileTool("").FormatCall(Args(
            ("path", "src/a.cs"),
            ("oldString", "x"),
            ("newString", "y"),
            ("replaceAll", true)));

        Assert.Equal("src/a.cs (all)", summary);
    }

    [Fact]
    public void FilePatch_ShowsPathAndLineRange()
    {
        var summary = new FilePatchTool("").FormatCall(Args(
            ("path", "src/a.cs"),
            ("startLine", 12),
            ("endLine", 45),
            ("newContent", "replacement")));

        Assert.Equal("src/a.cs:12-45", summary);
    }

    [Fact]
    public void ExecuteCommand_ShowsTheCommandAndDropsTheTimeout()
    {
        var summary = new ExecuteCommandTool("").FormatCall(Args(
            ("command", "dotnet build"),
            ("timeoutSeconds", 60)));

        Assert.Equal("dotnet build", summary);
    }

    [Fact]
    public void ExecuteCommand_LongCommand_IsClippedToOneLine()
    {
        var command = string.Join(' ', Enumerable.Range(0, 80).Select(i => $"arg{i}"));
        var summary = new ExecuteCommandTool("").FormatCall(Args(("command", command)));

        Assert.True(summary.Length <= 61, summary);
        Assert.EndsWith("…", summary);
        Assert.DoesNotContain("\n", summary);
    }

    [Fact]
    public void MultilineCommand_CollapsesToASingleLine()
    {
        var summary = new ExecuteCommandTool("").FormatCall(Args(
            ("command", "dotnet build\n--nologo\n  -v q")));

        Assert.Equal("dotnet build --nologo -v q", summary);
    }

    [Theory]
    [InlineData("GetBackgroundCommandOutput")]
    [InlineData("KillBackgroundCommand")]
    public void BackgroundById_ShowsOnlyTheId(string tool)
    {
        using var manager = new BackgroundCommandManager(Path.GetTempPath());
        ITool subject = tool == "GetBackgroundCommandOutput"
            ? new GetBackgroundCommandOutputTool(manager)
            : new KillBackgroundCommandTool(manager);

        var summary = subject.FormatCall(Args(
            ("id", "cmd-001"),
            ("tail", 0),
            ("waitSeconds", 0)));

        Assert.Equal("cmd-001", summary);
    }

    [Fact]
    public void Grep_ShowsPatternAndNonDefaultScope()
    {
        var summary = new GrepTool("").FormatCall(Args(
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
        var summary = new GrepTool("").FormatCall(Args(
            ("pattern", "Token"),
            ("path", "."),
            ("include", "*")));

        Assert.Equal("Token", summary);
    }

    [Fact]
    public void Glob_ShowsPatternOnly()
    {
        var summary = new GlobTool("").FormatCall(Args(
            ("pattern", "*.cs"),
            ("path", "src"),
            ("maxResults", 50),
            ("ignoreCase", true)));

        Assert.Equal("*.cs (src/)", summary);
    }

    [Fact]
    public void ListDirectory_CurrentDirectory_AddsNothing()
    {
        var summary = new ListDirectoryTool("").FormatCall(Args(
            ("path", "."),
            ("includeHidden", false),
            ("maxEntries", 200)));

        Assert.Equal(string.Empty, summary);
    }

    [Fact]
    public void ListDirectory_ShowsTheDirectory()
    {
        var summary = new ListDirectoryTool("").FormatCall(Args(("path", "src")));

        Assert.Equal("src", summary);
    }

    [Fact]
    public void StartSubagent_ShowsTheTaskAndTags()
    {
        using var manager = NewSubagentManager();
        var tool = new StartSubagentTool(new Dictionary<string, SubagentDefinition>(), manager);
        var summary = tool.FormatCall(Args(
            ("task", "Refactor the parser\nso it handles escapes."),
            ("agent", "reviewer"),
            ("model", "openai:gpt-4o")));

        Assert.Equal("Refactor the parser so it handles escapes. [reviewer|openai:gpt-4o]", summary);
    }

    [Fact]
    public void StartSubagent_LongTask_IsClippedButKeepsTheTags()
    {
        using var manager = NewSubagentManager();
        var tool = new StartSubagentTool(new Dictionary<string, SubagentDefinition>(), manager);
        var summary = tool.FormatCall(Args(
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
        using var manager = NewSubagentManager();
        var definitions = new Dictionary<string, SubagentDefinition>();
        ITool subject = tool switch
        {
            "CancelSubagent" => new CancelSubagentTool(definitions, manager),
            "MessageSubagent" => new MessageSubagentTool(definitions, manager),
            _ => new ResumeSubagentTool(definitions, manager),
        };

        var summary = subject.FormatCall(Args(
            ("id", "sub_1"),
            ("message", "please also check the tests")));

        Assert.Equal("sub_1", summary);
    }

    [Fact]
    public void NotifyParent_ShowsASnippetOfTheMessage()
    {
        var task = new SubagentTask("sub_0001", Def(), "the task");
        var summary = new NotifyParentTool(task).FormatCall(Args(
            ("message", "Which of these two options should I take?")));

        Assert.Equal("Which of these two options should I take?", summary);
    }

    [Fact]
    public void ArgumentlessTools_ShowNothing()
    {
        using var subagents = NewSubagentManager();
        using var background = new BackgroundCommandManager(Path.GetTempPath());

        Assert.Equal(string.Empty,
            new ListSubagentsTool(new Dictionary<string, SubagentDefinition>(), subagents)
                .FormatCall(new ToolCallArguments(null)));
        Assert.Equal(string.Empty,
            new CleanupBackgroundCommandsTool(background)
                .FormatCall(new ToolCallArguments(new Dictionary<string, object?>())));
    }

    [Fact]
    public void UnknownTool_FallsBackToKeyValuesWithoutThePayload()
    {
        var tool = new FunctionTool(AIFunctionFactory.Create(() => "ok", "FutureTool"));
        var summary = tool.FormatCall(Args(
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
        var tool = new FunctionTool(AIFunctionFactory.Create(() => "ok", "FutureTool"));
        var summary = tool.FormatCall(Args(("content", "just a payload")));

        Assert.Equal(string.Empty, summary);
    }

    [Fact]
    public void HugePayload_IsNeverFullyScanned()
    {
        // A megabyte of content must not end up in a console line, and counting its lines
        // must not allocate a string per line.
        var summary = new WriteFileTool("").FormatCall(Args(
            ("path", "big.txt"),
            ("content", new string('x', 1_000_000))));

        Assert.Equal("big.txt (1 MB)", summary);
    }

    [Fact]
    public void LargeSingleLineContent_ReportsASizeNotAnExactCount()
    {
        var summary = new WriteFileTool("").FormatCall(Args(
            ("path", "big.txt"),
            ("content", new string('x', 2_500_000))));

        Assert.Equal("big.txt (2.5 MB)", summary);
    }
}
