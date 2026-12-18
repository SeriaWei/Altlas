using Altlas.Tools;
using Xunit;

namespace Altlas.Tests;

public class ToolResultFormattingTests
{
    private readonly string _testDir;

    public ToolResultFormattingTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "altlas_fmt_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_testDir);
    }

    [Fact]
    public async Task ReadFile_SuppressesOutput_OnSuccess()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "hello");

        var tool = new ReadFileTool(_testDir);
        var result = await tool.Read("test.txt");

        var formatted = tool.FormatResult(result);
        Assert.Equal("", formatted); // success → suppress
    }

    [Fact]
    public async Task ReadFile_ShowsOutput_OnError()
    {
        var tool = new ReadFileTool(_testDir);
        var result = await tool.Read("nonexistent.txt");

        var formatted = tool.FormatResult(result);
        Assert.Contains("ERROR", formatted);
    }

    [Fact]
    public async Task WriteFile_SuppressesOutput_OnSuccess()
    {
        var tool = new WriteFileTool(_testDir);
        var result = await tool.Write("out.txt", "content");

        var formatted = tool.FormatResult(result);
        Assert.Equal("", formatted);
    }

    [Fact]
    public void EditFile_SuppressesOutput_OnSuccess()
    {
        // Consistent with ReadFile/WriteFile: success is silent, errors show.
        var tool = new EditFileTool(_testDir);
        var formatted = tool.FormatResult("[OK] Replaced 1 occurrence(s) in test.cs");
        Assert.Equal("", formatted);
    }

    [Fact]
    public void EditFile_ShowsOutput_OnError()
    {
        var tool = new EditFileTool(_testDir);
        var formatted = tool.FormatResult("[ERROR] String not found in test.cs");
        Assert.StartsWith("[ERROR]", formatted);
    }

    [Fact]
    public void FilePatch_SuppressesOutput_OnSuccess()
    {
        var tool = new FilePatchTool(_testDir);
        var formatted = tool.FormatResult("[OK] Replaced lines 2-4 (3 lines) with 1 lines in test.cs. New total: 3 lines");
        Assert.Equal("", formatted);
    }

    [Fact]
    public void FilePatch_ShowsOutput_OnError()
    {
        var tool = new FilePatchTool(_testDir);
        var formatted = tool.FormatResult("[ERROR] End line 10 exceeds file length (3 lines)");
        Assert.StartsWith("[ERROR]", formatted);
    }

    [Fact]
    public void Grep_ShowsOutput_AsSingleLineWithOverflow()
    {
        var tool = new GrepTool(_testDir);
        var manyResults = string.Join("\n", Enumerable.Range(0, 15).Select(i => $"file.cs:{i}: match"));
        var formatted = tool.FormatResult(manyResults);

        Assert.DoesNotContain("\n", formatted);
        Assert.Contains("file.cs:0:", formatted);
        Assert.Contains("file.cs:4:", formatted);
        Assert.DoesNotContain("file.cs:5:", formatted);
        Assert.Contains("(+10 more matches)", formatted);
    }

    [Fact]
    public void Glob_ShowsOutput_AsSingleLineWithOverflow()
    {
        var tool = new GlobTool(_testDir);
        var many = string.Join("\n", Enumerable.Range(0, 25).Select(i => $"dir/file{i}.cs"));
        var formatted = tool.FormatResult(many);

        Assert.DoesNotContain("\n", formatted);
        Assert.Contains("dir/file0.cs", formatted);
        Assert.Contains("dir/file9.cs", formatted);
        Assert.DoesNotContain("dir/file10.cs", formatted);
        Assert.Contains("(+15 more files)", formatted);
    }

    [Fact]
    public void ExecuteCommand_ShowsStructuredOutput_OnOneLine()
    {
        var tool = new ExecuteCommandTool(_testDir);
        var result = "[ExitCode: 0]\n--- STDOUT ---\nhello\nworld\n--- STDERR ---\nwarn";
        var formatted = tool.FormatResult(result);

        Assert.DoesNotContain("\n", formatted);
        Assert.Contains("[ExitCode: 0]", formatted);
        Assert.Contains("hello | world", formatted);
        Assert.Contains("stderr: warn", formatted);
    }

    [Fact]
    public void ExecuteCommand_PassesThroughErrors()
    {
        var tool = new ExecuteCommandTool(_testDir);
        var formatted = tool.FormatResult("[ERROR] Command timed out after 2s and was terminated.");

        Assert.StartsWith("[ERROR]", formatted);
    }

    [Fact]
    public void BackgroundCommand_ShowsTaskHeaderAndCommand_OnOneLine()
    {
        using var manager = new BackgroundCommandManager(_testDir);
        var tool = new StartBackgroundCommandTool(manager);
        var formatted = tool.FormatResult(
            "[Started: cmd-001 | pid 4242] dotnet build\nWorking directory: D:\\repo\nThe command is running in the background.");

        Assert.DoesNotContain("\n", formatted);
        Assert.Equal("[Started: cmd-001 | pid 4242] dotnet build", formatted);
    }

    [Fact]
    public void BackgroundCommand_Output_CollapsesStdoutPreview()
    {
        using var manager = new BackgroundCommandManager(_testDir);
        var tool = new GetBackgroundCommandOutputTool(manager);
        var raw = "[Task: cmd-001 | exit 0 | elapsed: 1.4s] dotnet test\n"
                + "--- STDOUT ---\nalpha\nbeta\ngamma\n--- STDERR ---\nwarn";

        var formatted = tool.FormatResult(raw);

        Assert.DoesNotContain("\n", formatted);
        Assert.Contains("[Task: cmd-001 | exit 0", formatted);
        Assert.Contains("dotnet test", formatted);
        Assert.Contains("alpha | beta | gamma", formatted);
        Assert.Contains("stderr: warn", formatted);
    }

    [Fact]
    public void BackgroundCommand_List_CapsTheEntries()
    {
        using var manager = new BackgroundCommandManager(_testDir);
        var tool = new ListBackgroundCommandsTool(manager);
        var raw = string.Join("\n", new[]
        {
            "[Background commands: 4]",
            "- cmd-001 [running | 0.4s] first",
            "- cmd-002 [exit 0 | 1.0s] second",
            "- cmd-003 [exit 1 | 2.0s] third",
            "- cmd-004 [running | 3.0s] fourth",
        });

        var formatted = tool.FormatResult(raw);

        Assert.DoesNotContain("\n", formatted);
        Assert.Contains("[Background commands: 4]", formatted);
        Assert.Contains("cmd-003", formatted);
        Assert.DoesNotContain("cmd-004", formatted);
        Assert.Contains("(+1 more)", formatted);
    }

    [Fact]
    public void BackgroundCommand_PassesThroughErrors()
    {
        using var manager = new BackgroundCommandManager(_testDir);
        var tool = new StartBackgroundCommandTool(manager);

        Assert.StartsWith("[ERROR]", tool.FormatResult("[ERROR] No background command with id 'cmd-999'."));
    }

    internal void Dispose()
    {
        if (Directory.Exists(_testDir))
            Directory.Delete(_testDir, true);
    }
}
