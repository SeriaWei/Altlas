using Altlas.Tools;
using Xunit;

namespace Altlas.Tests;

public class ToolFormatterTests
{
    private readonly string _testDir;

    public ToolFormatterTests()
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
    public void EditFile_ShowsOutput_OnSuccess()
    {
        var tool = new EditFileTool(_testDir);
        var formatted = tool.FormatResult("[OK] Replaced 1 occurrence(s) in test.cs");
        Assert.Contains("OK", formatted);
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

    internal void Dispose()
    {
        if (Directory.Exists(_testDir))
            Directory.Delete(_testDir, true);
    }
}
