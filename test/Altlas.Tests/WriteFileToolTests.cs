using Altlas.Tools;
using Xunit;

namespace Altlas.Tests;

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
