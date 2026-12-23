using Altlas.Tools;
using Xunit;

namespace Altlas.Tests;

public class FilePatchToolTests
{
    private readonly string _testDir;

    public FilePatchToolTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "altlas_tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_testDir);
    }

    [Fact]
    public async Task Patch_ReplacesLineRange()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllLinesAsync(filePath, new[] { "line1", "line2", "line3", "line4", "line5" });

        var tool = new FilePatchTool(_testDir);
        var result = await tool.Patch("test.txt", startLine: 2, endLine: 4, "replacement");

        var lines = await File.ReadAllLinesAsync(filePath);
        Assert.Equal(new[] { "line1", "replacement", "line5" }, lines);
        Assert.Contains("lines 2-4", result);
    }

    [Fact]
    public async Task Patch_ReplacesSingleLine()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllLinesAsync(filePath, new[] { "line1", "line2", "line3" });

        var tool = new FilePatchTool(_testDir);
        await tool.Patch("test.txt", startLine: 2, endLine: 2, "newline2");

        var lines = await File.ReadAllLinesAsync(filePath);
        Assert.Equal(new[] { "line1", "newline2", "line3" }, lines);
    }

    [Fact]
    public async Task Patch_ReplacesWithMultipleLines()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllLinesAsync(filePath, new[] { "a", "b", "c" });

        var tool = new FilePatchTool(_testDir);
        await tool.Patch("test.txt", startLine: 2, endLine: 2, "x\ny\nz");

        var lines = await File.ReadAllLinesAsync(filePath);
        Assert.Equal(new[] { "a", "x", "y", "z", "c" }, lines);
    }

    [Fact]
    public async Task Patch_InvalidRange_ReturnsError()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllLinesAsync(filePath, new[] { "a", "b" });

        var tool = new FilePatchTool(_testDir);
        var result = await tool.Patch("test.txt", startLine: 3, endLine: 2, "x");

        Assert.Contains("ERROR", result);
    }

    [Fact]
    public async Task Patch_EndBeyondFile_ReturnsError()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllLinesAsync(filePath, new[] { "a", "b" });

        var tool = new FilePatchTool(_testDir);
        var result = await tool.Patch("test.txt", startLine: 1, endLine: 10, "x");

        Assert.Contains("ERROR", result);
        Assert.Contains("exceeds file length", result);
    }

    [Fact]
    public async Task Patch_FileNotFound_ReturnsError()
    {
        var tool = new FilePatchTool(_testDir);
        var result = await tool.Patch("nonexistent.txt", 1, 1, "x");

        Assert.Contains("ERROR", result);
        Assert.Contains("File not found", result);
    }

    [Fact]
    public async Task Patch_PreservesLinesOutsideRange()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllLinesAsync(filePath, new[] { "keep_a", "replace_me", "keep_b" });

        var tool = new FilePatchTool(_testDir);
        await tool.Patch("test.txt", startLine: 2, endLine: 2, "replaced");

        var lines = await File.ReadAllLinesAsync(filePath);
        Assert.Equal(new[] { "keep_a", "replaced", "keep_b" }, lines);
    }

    [Fact]
    public async Task Patch_PreservesLfLineEndings()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "a\nb\nc");

        var tool = new FilePatchTool(_testDir);
        await tool.Patch("test.txt", startLine: 2, endLine: 2, "X");

        var content = await File.ReadAllTextAsync(filePath);
        Assert.Equal("a\nX\nc", content);
        Assert.DoesNotContain("\r", content);
    }

    [Fact]
    public async Task Patch_PreservesMissingTrailingNewline()
    {
        // Patching must not add a newline outside the replaced range.
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "a\nb"); // no trailing newline

        var tool = new FilePatchTool(_testDir);
        await tool.Patch("test.txt", startLine: 1, endLine: 1, "X");

        var content = await File.ReadAllTextAsync(filePath);
        Assert.Equal("X\nb", content);
    }

    [Fact]
    public async Task Patch_PreservesTrailingNewlineWhenItExists()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "a\nb\n"); // has trailing newline

        var tool = new FilePatchTool(_testDir);
        await tool.Patch("test.txt", startLine: 2, endLine: 2, "X");

        var content = await File.ReadAllTextAsync(filePath);
        Assert.Equal("a\nX\n", content);
    }

    [Fact]
    public async Task Patch_CrlfNewContent_SplitsOnBothLineEndings()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "a\nb\nc");

        var tool = new FilePatchTool(_testDir);
        await tool.Patch("test.txt", startLine: 2, endLine: 2, "x\r\ny");

        var lines = await File.ReadAllLinesAsync(filePath);
        Assert.Equal(new[] { "a", "x", "y", "c" }, lines);
    }

    internal void Dispose()
    {
        if (Directory.Exists(_testDir))
            Directory.Delete(_testDir, true);
    }
}
