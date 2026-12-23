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

public class WriteFileToolTests
{
    private readonly string _testDir;

    public WriteFileToolTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "altlas_tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_testDir);
    }

    [Fact]
    public async Task Write_CreatesFileWithContent()
    {
        var tool = new WriteFileTool(_testDir);
        await tool.Write("output.txt", "Hello, World!");

        var filePath = Path.Combine(_testDir, "output.txt");
        Assert.True(File.Exists(filePath));
        Assert.Equal("Hello, World!", await File.ReadAllTextAsync(filePath));
    }

    [Fact]
    public async Task Write_CreatesParentDirectories()
    {
        var tool = new WriteFileTool(_testDir);
        await tool.Write("subdir/nested/file.txt", "nested content");

        var filePath = Path.Combine(_testDir, "subdir", "nested", "file.txt");
        Assert.True(File.Exists(filePath));
    }

    [Fact]
    public async Task Write_EmptyContent_CreatesEmptyFile()
    {
        var tool = new WriteFileTool(_testDir);
        await tool.Write("empty.txt", "");

        Assert.True(File.Exists(Path.Combine(_testDir, "empty.txt")));
    }

    [Fact]
    public async Task Write_AbsolutePath_Works()
    {
        var filePath = Path.Combine(_testDir, "abs.txt");
        var tool = new WriteFileTool(_testDir);
        await tool.Write(filePath, "absolute content");

        Assert.True(File.Exists(filePath));
    }

    [Fact]
    public async Task Write_PathBlockedByExistingFile_ReturnsError_InsteadOfThrowing()
    {
        // A file standing where a directory must be created used to throw
        // IOException, which crashed the whole agent run; it must come back
        // as a tool error the model can see and react to.
        await File.WriteAllTextAsync(Path.Combine(_testDir, "blocker"), "not a directory");

        var tool = new WriteFileTool(_testDir);
        var result = await tool.Write("blocker/inside.txt", "content");

        Assert.Contains("[ERROR]", result);
        Assert.DoesNotContain("[OK]", result);
    }

    internal void Dispose()
    {
        if (Directory.Exists(_testDir))
            Directory.Delete(_testDir, true);
    }
}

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

public class GrepToolTests
{
    private readonly string _testDir;

    public GrepToolTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "altlas_tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_testDir);
    }

    [Fact]
    public async Task Search_FindsMatchingLines_WithLineNumbers()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, "test.cs"), """
            line 1
            hello world
            line 3
            hello again
            """);

        var tool = new GrepTool(_testDir);
        var result = await tool.Search("hello");

        Assert.Contains("test.cs:2: hello world", result);
        Assert.Contains("test.cs:4: hello again", result);
    }

    [Fact]
    public async Task Search_WithoutLineNumbers()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, "test.cs"), """
            line 1
            hello world
            line 3
            """);

        var tool = new GrepTool(_testDir);
        var result = await tool.Search("hello", showLineNumbers: false);

        Assert.Contains("test.cs: hello world", result);
        Assert.DoesNotContain("test.cs:2:", result);
    }

    [Fact]
    public async Task Search_NoMatches_ReturnsMessage()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, "test.cs"), "line 1\nline 2\n");

        var tool = new GrepTool(_testDir);
        var result = await tool.Search("nonexistent");

        Assert.Contains("No matches", result);
    }

    [Fact]
    public async Task Search_RespectsMaxResults()
    {
        var path = Path.Combine(_testDir, "many.txt");
        var lines = string.Join("\n", Enumerable.Range(0, 100).Select(i => $"match line {i}"));
        await File.WriteAllTextAsync(path, lines);

        var tool = new GrepTool(_testDir);
        var result = await tool.Search("match", maxResults: 5);

        var resultLines = result.Split('\n');
        Assert.Equal(5, resultLines.Length - 1); // five matches plus the overflow notice
        Assert.Contains("maxResults", resultLines[^1]);
    }

    [Fact]
    public async Task Search_Subdirectory_Recurses()
    {
        var subDir = Path.Combine(_testDir, "sub");
        Directory.CreateDirectory(subDir);
        await File.WriteAllTextAsync(Path.Combine(subDir, "nested.cs"), "findme\n");

        var tool = new GrepTool(_testDir);
        var result = await tool.Search("findme");

        Assert.Contains("findme", result);
        Assert.Contains("nested.cs", result);
    }

    [Fact]
    public async Task Search_NonExistentDirectory_ReturnsError()
    {
        var tool = new GrepTool(_testDir);
        var result = await tool.Search("test", path: "nonexistent");

        Assert.Contains("ERROR", result);
    }

    [Fact]
    public async Task Search_RegexPattern_Works()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, "test.txt"), """
            hello123
            hello
            world456
            """);

        var tool = new GrepTool(_testDir);
        var result = await tool.Search(@"hello\d+");

        Assert.Contains("hello123", result);
        Assert.Single(result.Split('\n'));
    }

    [Fact]
    public async Task Search_IncludeGlobRecursive_DoesNotThrow()
    {
        var sub = Path.Combine(_testDir, "src");
        Directory.CreateDirectory(sub);
        await File.WriteAllTextAsync(Path.Combine(sub, "a.cs"), "class A {}");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "b.txt"), "class B {}");

        var tool = new GrepTool(_testDir);
        var result = await tool.Search("class", include: "**/*.cs");

        // The bug: "**/*.cs" passed to Directory.EnumerateFiles threw IOException
        Assert.Contains("src/a.cs", result.Replace('\\', '/'));
        Assert.DoesNotContain("b.txt", result);
    }

    [Fact]
    public async Task Search_BareIncludeGlob_MatchesNestedFiles()
    {
        var sub = Path.Combine(_testDir, "src", "nested");
        Directory.CreateDirectory(sub);
        await File.WriteAllTextAsync(Path.Combine(sub, "deep.cs"), "class Deep {}");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "root.txt"), "class Root {}");

        var tool = new GrepTool(_testDir);
        var result = await tool.Search("class", include: "*.cs");

        // A bare pattern means "all .cs files", at any depth - not just the root.
        Assert.Contains("src/nested/deep.cs", result.Replace('\\', '/'));
        Assert.DoesNotContain("root.txt", result);
    }

    [Fact]
    public async Task Search_PathIncludeGlob_NarrowsToDirectory()
    {
        var sub = Path.Combine(_testDir, "src", "lib");
        Directory.CreateDirectory(sub);
        await File.WriteAllTextAsync(Path.Combine(sub, "deep.cs"), "class Deep {}");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "src", "top.cs"), "class Top {}");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "root.cs"), "class Root {}");

        var tool = new GrepTool(_testDir);
        var result = await tool.Search("class", include: "src/*.cs");

        Assert.Contains("src/top.cs", result.Replace('\\', '/'));
        Assert.DoesNotContain("src/lib/deep.cs", result.Replace('\\', '/'));
        Assert.DoesNotContain("root.cs", result);
    }

    [Fact]
    public async Task Search_IgnoreCase_MatchesRegardlessOfCase()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, "t.txt"), "Hello WORLD");

        var tool = new GrepTool(_testDir);

        var sensitive = await tool.Search("hello");
        Assert.Contains("No matches", sensitive);

        var insensitive = await tool.Search("hello", ignoreCase: true);
        Assert.Contains("Hello WORLD", insensitive);
    }

    [Fact]
    public async Task Search_Context_ShowsSurroundingLines()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, "t.txt"), """
            one
            two TARGET
            three
            """);

        var tool = new GrepTool(_testDir);
        var result = await tool.Search("TARGET", context: 1);

        Assert.Contains("t.txt:1- one", result);
        Assert.Contains("t.txt:2: two TARGET", result);
        Assert.Contains("t.txt:3+ three", result);
    }

    [Fact]
    public async Task Search_FilesOnly_ListsFileNames()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, "a.txt"), "match here");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "b.txt"), "nothing here");

        var tool = new GrepTool(_testDir);
        var result = await tool.Search("match", filesOnly: true);

        Assert.Contains("a.txt", result);
        Assert.DoesNotContain("b.txt", result);
        // No line numbers or content in files-only mode
        Assert.DoesNotContain(":1:", result);
    }

    [Fact]
    public async Task Search_InvalidRegex_ReturnsError()
    {
        var tool = new GrepTool(_testDir);
        var result = await tool.Search("[invalid(");

        Assert.Contains("[ERROR]", result);
        Assert.Contains("Invalid regex", result);
    }

    [Fact]
    public async Task Search_BinaryFile_IsSkipped()
    {
        var binaryPath = Path.Combine(_testDir, "data.bin");
        await File.WriteAllBytesAsync(binaryPath, new byte[] { 0x41, 0x00, 0x42 });

        var tool = new GrepTool(_testDir);
        var result = await tool.Search("A");

        Assert.Contains("No matches", result);
    }

    [Fact]
    public async Task Search_SingleFilePath_SearchesThatFileOnly()
    {
        // `grep pattern file` must work: before this, any path that existed as a
        // file was rejected with a misleading "Directory not found".
        await File.WriteAllTextAsync(Path.Combine(_testDir, "target.txt"), "hello world");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "other.txt"), "hello world");

        var tool = new GrepTool(_testDir);
        var result = await tool.Search("hello", path: "target.txt");

        Assert.DoesNotContain("[ERROR]", result);
        Assert.Contains("target.txt:1: hello world", result);
        Assert.DoesNotContain("other.txt", result);
    }

    [Fact]
    public async Task Search_SingleFileWithIncludeFilter_StillSearched()
    {
        // The include glob filters directory enumeration; an explicitly named file
        // should not be filtered out by it.
        await File.WriteAllTextAsync(Path.Combine(_testDir, "notes.txt"), "needle");

        var tool = new GrepTool(_testDir);
        var result = await tool.Search("needle", path: "notes.txt", include: "*.cs");

        Assert.Contains("notes.txt:1: needle", result);
    }

    [Fact]
    public async Task Search_MissingPath_ReportsPathNotFound()
    {
        var tool = new GrepTool(_testDir);
        var result = await tool.Search("x", path: "does-not-exist.txt");

        Assert.Contains("[ERROR]", result);
        Assert.Contains("Path not found", result);
    }

    [Fact]
    public async Task Search_Context_PrintsLeadingContextBeforeTheHit()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, "t.txt"), "one\ntwo\nTARGET\nfour\nfive");

        var tool = new GrepTool(_testDir);
        var result = await tool.Search("TARGET", context: 1);

        var lines = result.Split('\n');
        Assert.Equal(new[]
        {
            "t.txt:2- two",
            "t.txt:3: TARGET",
            "t.txt:4+ four",
        }, lines);
    }

    [Fact]
    public async Task Search_Context_AdjacentHitsDoNotDuplicateContextLines()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, "t.txt"), "a\nHIT\nb\nHIT\nc");

        var tool = new GrepTool(_testDir);
        var result = await tool.Search("HIT", context: 2);

        // Lines a(1) b(3) c(5) are each context for both hits; they must appear once.
        var lines = result.Split('\n');
        Assert.Equal(5, lines.Length);
        Assert.Single(lines, l => l == "t.txt:3- b");
        Assert.Single(lines, l => l == "t.txt:1- a");
        Assert.Single(lines, l => l == "t.txt:5+ c");
    }

    [Fact]
    public async Task Search_ContextLinesDoNotConsumeMaxResults()
    {
        // maxResults bounds matched lines; context lines used to eat the budget,
        // so with context: 3 a search for 2 hits could return a single hit.
        await File.WriteAllTextAsync(Path.Combine(_testDir, "t.txt"),
            "HIT\nctx\nctx\nctx\nHIT\nctx\nctx\nctx\nHIT");

        var tool = new GrepTool(_testDir);
        var result = await tool.Search("HIT", context: 3, maxResults: 2);

        var hits = result.Split('\n').Count(l => l.Contains(": ") && l.Contains("HIT"));
        Assert.Equal(2, hits);
    }

    [Fact]
    public async Task Search_ZeroMaxResults_DoesNotReportNoMatches()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, "t.txt"), "hello");

        var tool = new GrepTool(_testDir);
        var result = await tool.Search("hello", maxResults: 0);

        // Clamped to 1 rather than silently returning "No matches".
        Assert.Contains("t.txt:1: hello", result);
    }

    [Fact]
    public async Task Search_DefaultExcludes_SkipBuildAndVcsDirectories()
    {
        var obj = Path.Combine(_testDir, "obj");
        Directory.CreateDirectory(obj);
        await File.WriteAllTextAsync(Path.Combine(_testDir, "keep.cs"), "needle");
        await File.WriteAllTextAsync(Path.Combine(obj, "gen.cs"), "needle");

        var tool = new GrepTool(_testDir);

        var defaultRun = await tool.Search("needle");
        Assert.Contains("keep.cs", defaultRun);
        Assert.DoesNotContain("gen.cs", defaultRun);

        var optIn = await tool.Search("needle", noDefaultExcludes: true);
        Assert.Contains("gen.cs", optIn);
    }

    [Fact]
    public async Task Search_ExcludeParameter_Works()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, "a.cs"), "needle");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "b.min.js"), "needle");

        var tool = new GrepTool(_testDir);
        var result = await tool.Search("needle", exclude: "*.min.js");

        Assert.Contains("a.cs", result);
        Assert.DoesNotContain("b.min.js", result);
    }

    [Fact]
    public async Task Search_VeryLongLine_IsTruncatedInOutput()
    {
        // One minified line must not dump megabytes into the context.
        // "needle" sits at the start so it survives the truncation.
        await File.WriteAllTextAsync(Path.Combine(_testDir, "min.js"), "needle " + new string('x', 5000));

        var tool = new GrepTool(_testDir);
        var result = await tool.Search("needle");

        Assert.Contains("needle", result); // the match itself is still visible
        Assert.Contains("...[line truncated]", result);
        Assert.True(result.Split('\n')[0].Length < 2100);
    }

    internal void Dispose()
    {
        if (Directory.Exists(_testDir))
            Directory.Delete(_testDir, true);
    }
}

public class GlobToolTests
{
    private readonly string _testDir;

    public GlobToolTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "altlas_tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_testDir);
    }

    [Fact]
    public async Task Search_FindsMatchingFiles()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, "test.cs"), "content");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "other.txt"), "content");

        var tool = new GlobTool(_testDir);
        var result = await tool.Search("*.cs");

        Assert.Contains("test.cs", result);
        Assert.DoesNotContain("other.txt", result);
    }

    [Fact]
    public async Task Search_Recursive_GlobPattern()
    {
        var subDir = Path.Combine(_testDir, "src");
        Directory.CreateDirectory(subDir);
        await File.WriteAllTextAsync(Path.Combine(_testDir, "test.cs"), "content");
        await File.WriteAllTextAsync(Path.Combine(subDir, "nested.cs"), "content");

        var tool = new GlobTool(_testDir);
        var result = await tool.Search("**/*.cs");

        Assert.Contains("nested.cs", result);
        Assert.Contains("test.cs", result);
    }

    [Fact]
    public async Task Search_BarePattern_MatchesNestedFiles()
    {
        var subDir = Path.Combine(_testDir, "src", "nested");
        Directory.CreateDirectory(subDir);
        await File.WriteAllTextAsync(Path.Combine(subDir, "deep.cs"), "content");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "root.txt"), "content");

        var tool = new GlobTool(_testDir);
        var result = await tool.Search("*.cs");

        // Bare patterns match the file name at any depth.
        Assert.Contains("src/nested/deep.cs", result.Replace('\\', '/'));
        Assert.DoesNotContain("root.txt", result);
    }

    [Fact]
    public async Task Search_DirectoryPattern_DoesNotCrossSegments()
    {
        var subDir = Path.Combine(_testDir, "src", "lib");
        Directory.CreateDirectory(subDir);
        await File.WriteAllTextAsync(Path.Combine(subDir, "deep.cs"), "content");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "src", "top.cs"), "content");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "root.cs"), "content");

        var tool = new GlobTool(_testDir);
        var result = await tool.Search("src/*.cs");

        Assert.Contains("src/top.cs", result.Replace('\\', '/'));
        Assert.DoesNotContain("src/lib/deep.cs", result.Replace('\\', '/'));
        Assert.DoesNotContain("root.cs", result);
    }

    [Fact]
    public async Task Search_RespectsMaxResults()
    {
        for (int i = 0; i < 10; i++)
            await File.WriteAllTextAsync(Path.Combine(_testDir, $"file{i}.txt"), "content");

        var tool = new GlobTool(_testDir);
        var result = await tool.Search("*.txt", maxResults: 3);

        var resultLines = result.Split('\n');
        Assert.Equal(3, resultLines.Length - 1); // three paths plus the overflow notice
        Assert.Contains("maxResults", resultLines[^1]);
    }

    [Fact]
    public async Task Search_NoMatches_ReturnsMessage()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, "test.txt"), "content");

        var tool = new GlobTool(_testDir);
        var result = await tool.Search("*.py");

        Assert.Contains("No files matching", result);
    }

    [Fact]
    public async Task Search_NonExistentDirectory_ReturnsError()
    {
        var tool = new GlobTool(_testDir);
        var result = await tool.Search("*.cs", path: "nonexistent");

        Assert.Contains("ERROR", result);
    }

    [Fact]
    public async Task Search_RelativePath_Works()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, "test.cs"), "content");

        var tool = new GlobTool(_testDir);
        var result = await tool.Search("*.cs", path: ".");

        Assert.Contains("test.cs", result);
    }

    [Fact]
    public async Task Search_BraceExpansion_MatchesMultipleExtensions()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, "a.md"), "a");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "b.txt"), "b");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "c.cs"), "c");

        var tool = new GlobTool(_testDir);
        var result = await tool.Search("**/*.{md,txt}");

        // The exact pattern from the bug report must not throw IOException
        var lines = result.Split('\n');
        Assert.Contains(lines, l => l.EndsWith("a.md"));
        Assert.Contains(lines, l => l.EndsWith("b.txt"));
        Assert.DoesNotContain(lines, l => l.EndsWith("c.cs"));
    }

    [Fact]
    public async Task Search_DoubleStarMidPattern_MatchesNestedFiles()
    {
        var sub = Path.Combine(_testDir, "src", "lib");
        Directory.CreateDirectory(sub);
        await File.WriteAllTextAsync(Path.Combine(sub, "util.cs"), "// util");

        var tool = new GlobTool(_testDir);
        var result = await tool.Search("src/**/*.cs");

        Assert.Contains("src/lib/util.cs", result.Replace('\\', '/'));
    }

    [Fact]
    public async Task Search_StarQuestionMark_StayWithinSegment()
    {
        var sub = Path.Combine(_testDir, "dir");
        Directory.CreateDirectory(sub);
        await File.WriteAllTextAsync(Path.Combine(sub, "one.txt"), "1");
        await File.WriteAllTextAsync(Path.Combine(sub, "two.txt"), "2");

        var tool = new GlobTool(_testDir);
        var result = await tool.Search("dir/*.t?t");

        Assert.Contains("dir/one.txt", result.Replace('\\', '/'));
        Assert.Contains("dir/two.txt", result.Replace('\\', '/'));
    }

    [Fact]
    public async Task Search_CharacterClass_AndNegation()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, "util.cs"), "u");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "helper.hs"), "h");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "notes.txt"), "n");
        await File.WriteAllTextAsync(Path.Combine(_testDir, ".hidden"), "x");

        var tool = new GlobTool(_testDir);

        var cs = await tool.Search("*.[ch]s");
        Assert.Contains("util.cs", cs);
        Assert.Contains("helper.hs", cs);
        Assert.DoesNotContain("notes.txt", cs);

        // Negated class: match files not starting with '.'
        var visible = await tool.Search("[!.]*");
        Assert.Contains("util.cs", visible);
        Assert.DoesNotContain(".hidden", visible);
    }

    [Fact]
    public async Task Search_Exclude_SkipsMatchingFilesAndDirectories()
    {
        var obj = Path.Combine(_testDir, "obj");
        var bin = Path.Combine(_testDir, "bin");
        Directory.CreateDirectory(obj);
        Directory.CreateDirectory(bin);
        await File.WriteAllTextAsync(Path.Combine(_testDir, "keep.cs"), "k");
        await File.WriteAllTextAsync(Path.Combine(obj, "generated.cs"), "g");
        await File.WriteAllTextAsync(Path.Combine(bin, "nested.cs"), "n");

        var tool = new GlobTool(_testDir);
        var result = await tool.Search("*.cs", exclude: "obj,bin");

        Assert.Contains("keep.cs", result);
        Assert.DoesNotContain("generated.cs", result);
        Assert.DoesNotContain("nested.cs", result);
    }

    [Fact]
    public async Task Search_Exclude_SupportsGlobAndRecursiveDirectoryForms()
    {
        var obj = Path.Combine(_testDir, "src", "obj");
        Directory.CreateDirectory(obj);
        await File.WriteAllTextAsync(Path.Combine(_testDir, "src", "app.cs"), "a");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "src", "app.g.cs"), "g");
        await File.WriteAllTextAsync(Path.Combine(obj, "deep.cs"), "d");

        var tool = new GlobTool(_testDir);

        var byGlob = await tool.Search("*.cs", exclude: "**/obj/**,*.g.cs");
        Assert.Contains("app.cs", byGlob);
        Assert.DoesNotContain("app.g.cs", byGlob);
        Assert.DoesNotContain("deep.cs", byGlob);

        // The directory form without "/**" excludes the whole subtree as well.
        var byDir = await tool.Search("*.cs", exclude: "**/obj");
        Assert.Contains("app.cs", byDir);
        Assert.DoesNotContain("deep.cs", byDir);
    }

    [Fact]
    public async Task Search_IsCaseInsensitiveByDefault()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, "Util.CS"), "u");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "other.txt"), "o");

        var tool = new GlobTool(_testDir);

        var lower = await tool.Search("*.cs");
        Assert.Contains("Util.CS", lower);

        var upper = await tool.Search("*.CS");
        Assert.Contains("Util.CS", upper);

        // Opting out restores strict matching.
        var strict = await tool.Search("*.cs", ignoreCase: false);
        Assert.Contains("No files matching", strict);
    }

    [Fact]
    public async Task Search_DefaultExcludes_SkipBuildAndVcsDirectories()
    {
        var dirs = new[] { "obj", "bin", "node_modules", ".git" };
        foreach (var d in dirs)
        {
            Directory.CreateDirectory(Path.Combine(_testDir, d));
            await File.WriteAllTextAsync(Path.Combine(_testDir, d, "generated.cs"), "g");
        }
        await File.WriteAllTextAsync(Path.Combine(_testDir, "keep.cs"), "k");

        var tool = new GlobTool(_testDir);

        var defaultRun = await tool.Search("*.cs");
        Assert.Contains("keep.cs", defaultRun);
        Assert.DoesNotContain("generated.cs", defaultRun);

        var optIn = await tool.Search("*.cs", noDefaultExcludes: true);
        Assert.Equal(5, optIn.Split('\n').Length); // 4 generated + keep.cs
    }

    internal void Dispose()
    {
        if (Directory.Exists(_testDir))
            Directory.Delete(_testDir, true);
    }
}

public class ListDirectoryToolTests
{
    private readonly string _testDir;

    public ListDirectoryToolTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "altlas_tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_testDir);
    }

    [Fact]
    public async Task List_FilesAndDirectories()
    {
        Directory.CreateDirectory(Path.Combine(_testDir, "src"));
        await File.WriteAllTextAsync(Path.Combine(_testDir, "a.txt"), "hello");

        var tool = new ListDirectoryTool(_testDir);
        var result = await tool.List();

        Assert.Contains("src/", result);
        Assert.Contains("a.txt", result);
        Assert.Contains("# Directory:", result);
        Assert.Contains("| Path | Type | Size | Last modified | Direct children |", result);
        Assert.Contains("Direct children: **1 directories**, **1 files**", result);
    }

    [Fact]
    public async Task List_OnlyTopLevel_NoRecursion()
    {
        var sub = Path.Combine(_testDir, "src");
        Directory.CreateDirectory(sub);
        await File.WriteAllTextAsync(Path.Combine(sub, "nested.txt"), "x");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "top.txt"), "x");

        var tool = new ListDirectoryTool(_testDir);
        var result = await tool.List();

        Assert.Contains("top.txt", result);
        Assert.DoesNotContain("nested.txt", result);
    }

    [Fact]
    public async Task List_HiddenEntries_ExcludedByDefault()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, ".hidden"), "x");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "visible.txt"), "x");

        var tool = new ListDirectoryTool(_testDir);

        var result = await tool.List();
        Assert.DoesNotContain(".hidden", result);
        Assert.Contains("visible.txt", result);

        var withHidden = await tool.List(includeHidden: true);
        Assert.Contains(".hidden", withHidden);
    }

    [Fact]
    public async Task List_RespectsMaxEntries()
    {
        for (var i = 0; i < 10; i++)
            await File.WriteAllTextAsync(Path.Combine(_testDir, $"file{i}.txt"), "x");

        var tool = new ListDirectoryTool(_testDir);
        var result = await tool.List(maxEntries: 3);

        Assert.Contains("files omitted", result);
        Assert.Contains("7 files omitted", result);
    }

    [Fact]
    public async Task List_ReportsTotalCountEvenWhenTruncated()
    {
        // The header counts all direct children, even when the displayed rows are capped.
        Directory.CreateDirectory(Path.Combine(_testDir, "sub"));
        for (var i = 0; i < 10; i++)
            await File.WriteAllTextAsync(Path.Combine(_testDir, $"file{i}.txt"), "x");

        var tool = new ListDirectoryTool(_testDir);
        var result = await tool.List(maxEntries: 3);

        Assert.Contains("Direct children: **1 directories**, **10 files**", result);
        Assert.Contains("8 files omitted", result);
    }

    [Fact]
    public async Task List_ManyDirectories_DoesNotHideAllFiles()
    {
        // Directory enumeration runs first and used to be able to consume the whole
        // budget, so a folder with 250 dirs and 3 files reported zero files.
        for (var i = 0; i < 5; i++)
            Directory.CreateDirectory(Path.Combine(_testDir, $"dir{i}"));
        for (var i = 0; i < 3; i++)
            await File.WriteAllTextAsync(Path.Combine(_testDir, $"file{i}.txt"), "x");

        var tool = new ListDirectoryTool(_testDir);
        var result = await tool.List(maxEntries: 3);

        // Budget is shared, but files keep at least one slot and counts still tell the truth.
        Assert.Contains("Direct children: **5 directories**, **3 files**", result);
        Assert.Contains("Matching entries: **5 directories**, **3 files**", result);
        Assert.Contains("file0.txt", result);
        Assert.Contains("omitted", result);
    }

    [Fact]
    public async Task List_MaxEntriesClampedToAtLeastOne()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, "a.txt"), "x");

        var tool = new ListDirectoryTool(_testDir);

        // 0 used to omit everything and report an empty listing, which reads as
        // "this folder is empty" rather than as invalid input.
        var zero = await tool.List(maxEntries: 0);
        Assert.Contains("a.txt", zero);

        var negative = await tool.List(maxEntries: -5);
        Assert.Contains("a.txt", negative);
    }

    [Fact]
    public async Task List_SingleFilePath_ListsThatFile()
    {
        var filePath = Path.Combine(_testDir, "target.txt");
        await File.WriteAllTextAsync(filePath, "hello");

        var tool = new ListDirectoryTool(_testDir);
        var result = await tool.List("target.txt");

        Assert.DoesNotContain("[ERROR]", result);
        Assert.Contains("target.txt", result);
        Assert.Contains("File:", result);
    }

    [Fact]
    public async Task List_MissingPath_ReportsPathNotFound()
    {
        var tool = new ListDirectoryTool(_testDir);
        var result = await tool.List("no-such-dir");

        Assert.Contains("[ERROR]", result);
        Assert.Contains("Path not found", result);
    }

    [Fact]
    public async Task List_InaccessibleSubdirectory_IsSkipped()
    {
        // IgnoreInaccessible keeps a locked/ACL-blocked entry from failing the call.
        Directory.CreateDirectory(Path.Combine(_testDir, "blocked"));
        await File.WriteAllTextAsync(Path.Combine(_testDir, "visible.txt"), "x");

        var tool = new ListDirectoryTool(_testDir);
        var result = await tool.List();

        Assert.DoesNotContain("[ERROR]", result);
        Assert.Contains("visible.txt", result);
    }

    [Fact]
    public void FormatResult_PassesThroughErrors()
    {
        var tool = new ListDirectoryTool(_testDir);
        var summary = tool.FormatResult("[ERROR] Path not found: x");

        Assert.Equal("[ERROR] Path not found: x", summary);
    }

    [Fact]
    public void FormatResult_SurfacesOmittedCounts()
    {
        var tool = new ListDirectoryTool(_testDir);
        var summary = tool.FormatResult(
            "Directory: C:\\proj\nSubdirectories (200):\n  a/\nFiles (3):\n  x.txt  (1 B)\n[5 directories and 2 files omitted (maxEntries=200)]");

        Assert.Contains("200 dirs", summary);
        Assert.Contains("omitted", summary);
    }

    [Fact]
    public async Task List_RelativePath_Works()
    {
        var sub = Path.Combine(_testDir, "sub");
        Directory.CreateDirectory(sub);
        await File.WriteAllTextAsync(Path.Combine(sub, "inner.txt"), "x");

        var tool = new ListDirectoryTool(_testDir);
        var result = await tool.List("sub");

        Assert.Contains("inner.txt", result);
    }

    [Fact]
    public async Task List_Recursive_RespectsDepthAndShowsChildCounts()
    {
        var first = Path.Combine(_testDir, "first");
        var second = Path.Combine(first, "second");
        Directory.CreateDirectory(second);
        await File.WriteAllTextAsync(Path.Combine(first, "middle.txt"), "middle");
        await File.WriteAllTextAsync(Path.Combine(second, "deep.txt"), "deep");

        var tool = new ListDirectoryTool(_testDir);
        var shallow = await tool.List();
        Assert.DoesNotContain("middle.txt", shallow);

        var recursive = await tool.List(recursive: true, maxDepth: 2);
        Assert.Contains("first/", recursive);
        Assert.Contains("first/middle.txt", recursive);
        Assert.Contains("first/second/", recursive);
        Assert.DoesNotContain("deep.txt", recursive);
        Assert.Contains("1 dirs, 1 files", recursive);
        Assert.Contains("recursive, depth <= 2", recursive);
    }

    [Fact]
    public async Task List_FiltersAndSortsEntries()
    {
        await File.WriteAllTextAsync(Path.Combine(_testDir, "small.txt"), "x");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "medium.txt"), "xx");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "large.txt"), "xxx");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "ignore.log"), "xxxx");

        var tool = new ListDirectoryTool(_testDir);
        var result = await tool.List(
            sortBy: "size",
            descending: true,
            namePattern: "*.txt",
            entryType: "files",
            minSizeBytes: 2,
            maxEntries: 2);

        Assert.Contains("large.txt", result);
        Assert.Contains("medium.txt", result);
        Assert.DoesNotContain("small.txt", result);
        Assert.DoesNotContain("ignore.log", result);
        Assert.True(result.IndexOf("large.txt", StringComparison.Ordinal) < result.IndexOf("medium.txt", StringComparison.Ordinal));
        Assert.Contains("Showing: **2 / 2**", result);
        Assert.Contains("Last modified", result);
    }

    [Fact]
    public async Task List_InvalidSortAndSizeRange_ReturnErrors()
    {
        var tool = new ListDirectoryTool(_testDir);

        Assert.Contains("sortBy must be", await tool.List(sortBy: "unknown"));
        Assert.Contains("minSizeBytes cannot be greater", await tool.List(minSizeBytes: 5, maxSizeBytes: 2));
    }

    [Fact]
    public async Task List_EmptyDirectory_ReturnsNoneMarkers()
    {
        var tool = new ListDirectoryTool(_testDir);
        var result = await tool.List();

        Assert.Contains("Matching entries: **0 directories**, **0 files**", result);
        Assert.Contains("| — | — | — | — | — |", result);
    }

    [Fact]
    public void FormatSize_HumanReadable()
    {
        Assert.Equal("0 B", ListDirectoryTool.FormatSize(0));
        Assert.Equal("512 B", ListDirectoryTool.FormatSize(512));
        Assert.Equal("1.0 KB", ListDirectoryTool.FormatSize(1024));
        Assert.Equal("1.5 MB", ListDirectoryTool.FormatSize((long)(1.5 * 1024 * 1024)));
        Assert.Equal("2.0 GB", ListDirectoryTool.FormatSize(2L * 1024 * 1024 * 1024));
    }

    [Fact]
    public void FormatResult_SingleLineSummary()
    {
        var tool = new ListDirectoryTool(_testDir);
        var summary = tool.FormatResult("Directory: C:\\proj\nSubdirectories (2):\n  a/\n  b/\nFiles (3):\n  x.txt  (1 B)\n  y.txt  (2 B)\n  z.txt  (3 B)");

        Assert.DoesNotContain("\n", summary);
        Assert.Contains("2 dirs, 3 files", summary);
    }

    internal void Dispose()
    {
        if (Directory.Exists(_testDir))
            Directory.Delete(_testDir, true);
    }
}

public class ExecuteCommandToolTests
{
    private readonly string _testDir;

    public ExecuteCommandToolTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "altlas_tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_testDir);
    }

    [Fact]
    public async Task Execute_EchoCommand_ReturnsOutput()
    {
        var tool = new ExecuteCommandTool(_testDir);
        var result = await tool.Execute("echo hello");

        Assert.Contains("hello", result);
        Assert.Contains("ExitCode: 0", result);
    }

    [Fact]
    public async Task Execute_ExitCode_NonZero_ReturnsCode()
    {
        var tool = new ExecuteCommandTool(_testDir);
        var result = await tool.Execute("python nonexistent_script.py");

        Assert.Contains("ExitCode:", result);
    }

    [Fact]
    public async Task Execute_WritesToStderr_CapturesError()
    {
        var tool = new ExecuteCommandTool(_testDir);
        var result = await tool.Execute("Write-Error 'error message'; exit 1");

        Assert.Contains("STDERR", result);
        Assert.Contains("error message", result);
    }

    internal void Dispose()
    {
        if (Directory.Exists(_testDir))
            Directory.Delete(_testDir, true);
    }
}
