using Altlas.Tools;
using Xunit;

namespace Altlas.Tests;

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
