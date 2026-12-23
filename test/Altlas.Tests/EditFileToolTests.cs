using Altlas.Tools;
using Xunit;

namespace Altlas.Tests;

public class EditFileToolTests
{
    private readonly string _testDir;

    public EditFileToolTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "altlas_tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_testDir);
    }

    [Fact]
    public async Task Edit_ReplacesFirstOccurrence_WhenUnique()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "hello world unique hello");

        var tool = new EditFileTool(_testDir);
        var result = await tool.Edit("test.txt", "unique hello", "UNIQUE");

        var content = await File.ReadAllTextAsync(filePath);
        Assert.Equal("hello world UNIQUE", content);
        Assert.Contains("1 occurrence", result);
    }

    [Fact]
    public async Task Edit_MultipleMatches_ReturnsError_WhenReplaceAllFalse()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "hello world hello world");

        var tool = new EditFileTool(_testDir);
        var result = await tool.Edit("test.txt", "hello", "hi");

        Assert.Contains("ERROR", result);
        Assert.Contains("2 occurrences", result);
        Assert.Contains("replaceAll=true", result);
    }

    [Fact]
    public async Task Edit_MultipleMatches_ReplacesAll_WhenReplaceAllTrue()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "hello world hello world");

        var tool = new EditFileTool(_testDir);
        var result = await tool.Edit("test.txt", "hello", "hi", replaceAll: true);

        var content = await File.ReadAllTextAsync(filePath);
        Assert.Equal("hi world hi world", content);
        Assert.Contains("2 occurrence", result);
    }

    [Fact]
    public async Task Edit_ThreeMatches_ReportsCorrectCount_WhenReplaceAllTrue()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "hello hello hello");

        var tool = new EditFileTool(_testDir);
        var result = await tool.Edit("test.txt", "hello", "hi", replaceAll: true);

        var content = await File.ReadAllTextAsync(filePath);
        Assert.Equal("hi hi hi", content);
        Assert.Contains("3 occurrence", result);
    }

    [Fact]
    public async Task Edit_StringNotFound_ReturnsError()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "hello world");

        var tool = new EditFileTool(_testDir);
        var result = await tool.Edit("test.txt", "nonexistent", "replacement");

        Assert.Contains("ERROR", result);
        Assert.Contains("String not found", result);
    }

    [Fact]
    public async Task Edit_StringNotFound_ErrorDoesNotEchoTheSearchText()
    {
        // The model already knows what it searched for; echoing a large needle
        // back would bloat the error without helping.
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "hello world");

        var tool = new EditFileTool(_testDir);
        var longNeedle = new string('x', 500);
        var result = await tool.Edit("test.txt", longNeedle, "replacement");

        Assert.Contains("String not found", result);
        Assert.DoesNotContain(longNeedle, result);
    }

    [Fact]
    public async Task Edit_FileNotFound_ReturnsError()
    {
        var tool = new EditFileTool(_testDir);
        var result = await tool.Edit("nonexistent.txt", "old", "new");

        Assert.Contains("ERROR", result);
        Assert.Contains("File not found", result);
    }

    [Fact]
    public async Task Edit_MultilineString_Works()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "line1\nline2\nline3");

        var tool = new EditFileTool(_testDir);
        await tool.Edit("test.txt", "line2", "LINE2");

        var content = await File.ReadAllTextAsync(filePath);
        Assert.Equal("line1\nLINE2\nline3", content);
    }

    [Fact]
    public async Task Edit_CrlfFile_LfOldString_Succeeds()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "line1\r\nline2\r\nline3");

        var tool = new EditFileTool(_testDir);
        var result = await tool.Edit("test.txt", "line1\nline2", "ONE\nTWO");

        Assert.Contains("1 occurrence", result);
        var content = await File.ReadAllTextAsync(filePath);
        // Replacement uses the file's dominant CRLF; untouched lines keep CRLF.
        Assert.Equal("ONE\r\nTWO\r\nline3", content);
    }

    [Fact]
    public async Task Edit_LfFile_CrlfOldString_Succeeds()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "line1\nline2\nline3");

        var tool = new EditFileTool(_testDir);
        var result = await tool.Edit("test.txt", "line1\r\nline2", "ONE\r\nTWO");

        Assert.Contains("1 occurrence", result);
        var content = await File.ReadAllTextAsync(filePath);
        Assert.Equal("ONE\nTWO\nline3", content);
    }

    [Fact]
    public async Task Edit_CrlfFile_ExactMatch_StillWorks()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "a\r\nb\r\nc");

        var tool = new EditFileTool(_testDir);
        await tool.Edit("test.txt", "a\r\nb", "x\r\ny");

        var content = await File.ReadAllTextAsync(filePath);
        Assert.Equal("x\r\ny\r\nc", content);
    }

    [Fact]
    public async Task Edit_NormalizedReplaceAll_ReplacesEveryMatch()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "x\r\ny\r\nx\r\ny");

        var tool = new EditFileTool(_testDir);
        var result = await tool.Edit("test.txt", "x\ny", "X\nY", replaceAll: true);

        Assert.Contains("2 occurrence", result);
        var content = await File.ReadAllTextAsync(filePath);
        Assert.Equal("X\r\nY\r\nX\r\nY", content);
    }

    [Fact]
    public async Task Edit_NormalizedMultipleMatches_ReturnsError_WhenReplaceAllFalse()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "x\r\ny\r\nx\r\ny");

        var tool = new EditFileTool(_testDir);
        var result = await tool.Edit("test.txt", "x\ny", "X\nY");

        Assert.Contains("ERROR", result);
        Assert.Contains("2 occurrences", result);
        Assert.Contains("replaceAll=true", result);
    }

    [Fact]
    public async Task Edit_MixedLineEndings_ReplacesOnlyMatchedRange()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "a\r\nb\nc");

        var tool = new EditFileTool(_testDir);
        await tool.Edit("test.txt", "a\nb", "X\nY");

        var content = await File.ReadAllTextAsync(filePath);
        // The untouched "c" line keeps its original LF; the replacement uses
        // the dominant CRLF.
        Assert.Equal("X\r\nY\nc", content);
    }

    [Fact]
    public async Task Edit_EmptyOldString_ReturnsError()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "hello");

        var tool = new EditFileTool(_testDir);
        var result = await tool.Edit("test.txt", "", "x");

        Assert.Contains("ERROR", result);
    }

    internal void Dispose()
    {
        if (Directory.Exists(_testDir))
            Directory.Delete(_testDir, true);
    }
}
