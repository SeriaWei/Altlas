using Altlas.Tools;
using Xunit;

namespace Altlas.Tests;

public class ReadFileToolTests
{
    private readonly string _testDir;

    public ReadFileToolTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "altlas_tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_testDir);
    }

    [Fact]
    public async Task Read_ExistingFile_ReturnsContentWithLineNumbers()
    {
        var filePath = Path.Combine(_testDir, "test.txt");
        await File.WriteAllLinesAsync(filePath, new[] { "line1", "line2", "line3" });

        var tool = new ReadFileTool(_testDir);
        var result = await tool.Read("test.txt");

        Assert.Contains("1 | line1", result);
        Assert.Contains("2 | line2", result);
        Assert.Contains("3 | line3", result);
        Assert.Contains("total 3 lines", result);
    }

    [Fact]
    public async Task Read_NonExistentFile_ReturnsError()
    {
        var tool = new ReadFileTool(_testDir);
        var result = await tool.Read("nonexistent.txt");

        Assert.Contains("ERROR", result);
        Assert.Contains("File not found", result);
    }

    [Fact]
    public async Task Read_AbsolutePath_Works()
    {
        var filePath = Path.Combine(_testDir, "abs.txt");
        await File.WriteAllTextAsync(filePath, "absolute path content");

        var tool = new ReadFileTool(_testDir);
        var result = await tool.Read(filePath);

        Assert.Contains("absolute path content", result);
    }

    [Fact]
    public async Task Read_WithOffset_ReturnsFromLine()
    {
        var filePath = Path.Combine(_testDir, "lines.txt");
        await File.WriteAllLinesAsync(filePath, new[] { "a", "b", "c", "d", "e" });

        var tool = new ReadFileTool(_testDir);
        // offset is 1-based and matches the displayed line numbers: offset 3 starts at "c".
        var result = await tool.Read("lines.txt", offset: 3, limit: 2);

        Assert.Contains("3 | c", result);
        Assert.Contains("4 | d", result);
        Assert.DoesNotContain("2 | b", result);
        Assert.Contains("total 5 lines", result);
        Assert.Contains("offset=5", result); // more lines remain: continuation hint
    }

    [Fact]
    public async Task Read_WithLimit_ReturnsPartialFile()
    {
        var filePath = Path.Combine(_testDir, "partial.txt");
        await File.WriteAllLinesAsync(filePath, new[] { "1", "2", "3", "4", "5" });

        var tool = new ReadFileTool(_testDir);
        var result = await tool.Read("partial.txt", limit: 3);

        Assert.Contains("1 | 1", result);
        Assert.Contains("2 | 2", result);
        Assert.Contains("3 | 3", result);
        Assert.DoesNotContain("4 |", result);
        Assert.Contains("3 lines shown, total 5 lines", result);
    }

    [Fact]
    public async Task Read_OffsetBeyondEnd_ReturnsEmpty()
    {
        var filePath = Path.Combine(_testDir, "short.txt");
        await File.WriteAllLinesAsync(filePath, new[] { "only line" });

        var tool = new ReadFileTool(_testDir);
        var result = await tool.Read("short.txt", offset: 10);

        Assert.Contains("empty", result);
        Assert.Contains("Total lines: 1", result);
    }

    [Fact]
    public async Task Read_LargeFile_ReturnsAllLines()
    {
        var filePath = Path.Combine(_testDir, "large.txt");
        var lines = Enumerable.Range(0, 1000).Select(i => $"line{i}").ToArray();
        await File.WriteAllLinesAsync(filePath, lines);

        var tool = new ReadFileTool(_testDir);
        var result = await tool.Read("large.txt");

        Assert.Contains("1000 | line999", result);
        Assert.Contains("total 1000 lines", result);
    }

    [Fact]
    public async Task Read_LargeFile_TruncatesAtLineCap_WithContinuation()
    {
        var filePath = Path.Combine(_testDir, "big.txt");
        var lines = Enumerable.Range(0, 3000).Select(i => $"line{i}").ToArray();
        await File.WriteAllLinesAsync(filePath, lines);

        var tool = new ReadFileTool(_testDir);
        var result = await tool.Read("big.txt");

        Assert.Contains("2000 | line1999", result);
        Assert.DoesNotContain("2001 |", result);
        Assert.Contains("total 3000 lines", result);
        Assert.Contains("offset=2001", result); // tells the model where to continue
    }

    [Fact]
    public async Task Read_LimitAboveCap_IsClampedToCap()
    {
        var filePath = Path.Combine(_testDir, "big.txt");
        var lines = Enumerable.Range(0, 3000).Select(i => $"line{i}").ToArray();
        await File.WriteAllLinesAsync(filePath, lines);

        var tool = new ReadFileTool(_testDir);
        var result = await tool.Read("big.txt", limit: 5000);

        Assert.Contains("2000 | line1999", result);
        Assert.DoesNotContain("2001 |", result);
    }

    [Fact]
    public async Task Read_OffsetIsOneBased_MatchesDisplayedLineNumbers()
    {
        var filePath = Path.Combine(_testDir, "lines.txt");
        await File.WriteAllLinesAsync(filePath, new[] { "a", "b", "c" });

        var tool = new ReadFileTool(_testDir);
        var result = await tool.Read("lines.txt", offset: 2, limit: 1);

        Assert.Contains("2 | b", result);
    }

    [Fact]
    public async Task Read_ZeroOffset_TreatedAsFirstLine()
    {
        var filePath = Path.Combine(_testDir, "lines.txt");
        await File.WriteAllLinesAsync(filePath, new[] { "a", "b" });

        var tool = new ReadFileTool(_testDir);
        var result = await tool.Read("lines.txt", offset: 0);

        Assert.Contains("1 | a", result);
    }

    [Fact]
    public async Task Read_BinaryFile_ReturnsError()
    {
        var filePath = Path.Combine(_testDir, "data.bin");
        await File.WriteAllBytesAsync(filePath, new byte[] { 0x41, 0x00, 0x42 });

        var tool = new ReadFileTool(_testDir);
        var result = await tool.Read("data.bin");

        Assert.Contains("[ERROR]", result);
        Assert.Contains("Binary", result);
    }

    [Fact]
    public async Task Read_Utf16FileWithBom_IsDecodedAutomatically()
    {
        // Encoding is auto-detected: a UTF-16 BOM wins over the NUL-byte binary
        // heuristic (its content legitimately contains NUL bytes).
        var filePath = Path.Combine(_testDir, "utf16.txt");
        await File.WriteAllTextAsync(filePath, "hello utf16", System.Text.Encoding.Unicode);

        var tool = new ReadFileTool(_testDir);
        var result = await tool.Read("utf16.txt");

        Assert.DoesNotContain("[ERROR]", result);
        Assert.Contains("hello utf16", result);
    }

    [Fact]
    public async Task Read_VeryLongLine_TruncatedWithMarker()
    {
        var filePath = Path.Combine(_testDir, "min.js");
        await File.WriteAllTextAsync(filePath, new string('x', 50_000));

        var tool = new ReadFileTool(_testDir);
        var result = await tool.Read("min.js");

        Assert.Contains("...[truncated]", result);
        // Ordinal: xUnit's default culture-sensitive IndexOf is pathologically slow on a
        // long run of one character and turns this assertion into seconds of test time.
        Assert.False(result.Contains(new string('x', 40_000), StringComparison.Ordinal)); // the full line is not echoed
    }

    internal void Dispose()
    {
        if (Directory.Exists(_testDir))
            Directory.Delete(_testDir, true);
    }
}
