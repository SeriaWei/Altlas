using Altlas.Core;
using Altlas.Tools;
using Xunit;

namespace Altlas.Tests;

public class FileToolSafetyTests
{
    private readonly string _testDir;

    public FileToolSafetyTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "altlas_safety_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_testDir);
    }

    private (ReadFileTool Read, WriteFileTool Write, EditFileTool Edit, FilePatchTool Patch) NewTrackedTools()
    {
        var workspace = new WorkspaceContext(_testDir)
        {
            FileReads = new FileReadTracker(),
        };
        return (
            new ReadFileTool(workspace),
            new WriteFileTool(workspace),
            new EditFileTool(workspace),
            new FilePatchTool(workspace));
    }

    [Fact]
    public async Task Edit_ExistingFile_RequiresReadFirst()
    {
        var filePath = Path.Combine(_testDir, "a.txt");
        await File.WriteAllTextAsync(filePath, "hello world");
        var tools = NewTrackedTools();

        var blocked = await tools.Edit.Edit("a.txt", "world", "there");
        Assert.Contains("[ERROR]", blocked);
        Assert.Contains("has not been read", blocked);
        Assert.Equal("hello world", await File.ReadAllTextAsync(filePath));

        await tools.Read.Read("a.txt");
        var edited = await tools.Edit.Edit("a.txt", "world", "there");
        Assert.Contains("[OK]", edited);
        Assert.Equal("hello there", await File.ReadAllTextAsync(filePath));
    }

    [Fact]
    public async Task Write_ExistingFile_RequiresRead_NewFileDoesNot()
    {
        var filePath = Path.Combine(_testDir, "a.txt");
        await File.WriteAllTextAsync(filePath, "old");
        var tools = NewTrackedTools();

        var blocked = await tools.Write.Write("a.txt", "new");
        Assert.Contains("[ERROR]", blocked);
        Assert.Contains("has not been read", blocked);
        Assert.Equal("old", await File.ReadAllTextAsync(filePath));

        var created = await tools.Write.Write("brand-new.txt", "content");
        Assert.Contains("[OK]", created);

        await tools.Read.Read("a.txt");
        var overwritten = await tools.Write.Write("a.txt", "new");
        Assert.Contains("[OK]", overwritten);
        Assert.Equal("new", await File.ReadAllTextAsync(filePath));
    }

    [Fact]
    public async Task Edit_FileChangedAfterRead_IsRejectedUntilReadAgain()
    {
        var filePath = Path.Combine(_testDir, "a.txt");
        await File.WriteAllTextAsync(filePath, "hello world");
        var tools = NewTrackedTools();

        await tools.Read.Read("a.txt");
        await File.WriteAllTextAsync(filePath, "hello world changed outside");

        var stale = await tools.Edit.Edit("a.txt", "world", "there");
        Assert.Contains("[ERROR]", stale);
        Assert.Contains("changed since it was last read", stale);

        await tools.Read.Read("a.txt");
        var edited = await tools.Edit.Edit("a.txt", "world", "there");
        Assert.Contains("[OK]", edited);
    }

    [Fact]
    public async Task Patch_ExistingFile_RequiresReadFirst()
    {
        var filePath = Path.Combine(_testDir, "a.txt");
        await File.WriteAllTextAsync(filePath, "one\ntwo\nthree");
        var tools = NewTrackedTools();

        var blocked = await tools.Patch.Patch("a.txt", 2, 2, "TWO");
        Assert.Contains("[ERROR]", blocked);
        Assert.Contains("has not been read", blocked);

        await tools.Read.Read("a.txt");
        var patched = await tools.Patch.Patch("a.txt", 2, 2, "TWO");
        Assert.Contains("[OK]", patched);
        Assert.Contains("TWO", await File.ReadAllTextAsync(filePath));
    }

    [Fact]
    public async Task Edit_MultipleMatches_ReportsMatchingLines()
    {
        var filePath = Path.Combine(_testDir, "a.txt");
        await File.WriteAllTextAsync(filePath, "hello\nworld\nhello");
        var tool = new EditFileTool(_testDir);

        var result = await tool.Edit("a.txt", "hello", "hi");

        Assert.Contains("2 occurrences", result);
        Assert.Contains("lines 1, 3", result);
    }

    [Fact]
    public async Task Edit_NotFound_ReportsClosestWhitespaceMatch()
    {
        var filePath = Path.Combine(_testDir, "a.txt");
        await File.WriteAllTextAsync(filePath, "  hello();\nnext");
        var tool = new EditFileTool(_testDir);

        var result = await tool.Edit("a.txt", "    hello();", "bye();");

        Assert.Contains("String not found", result);
        Assert.Contains("Closest match at line 1", result);
    }

    [Fact]
    public async Task Edit_IdenticalStrings_IsRejected()
    {
        var filePath = Path.Combine(_testDir, "a.txt");
        await File.WriteAllTextAsync(filePath, "hello");
        var tool = new EditFileTool(_testDir);

        var result = await tool.Edit("a.txt", "hello", "hello");

        Assert.Contains("[ERROR]", result);
        Assert.Contains("identical", result);
    }

    [Fact]
    public async Task Search_RespectsGitIgnoreAndHiddenByDefault()
    {
        Directory.CreateDirectory(Path.Combine(_testDir, "build"));
        Directory.CreateDirectory(Path.Combine(_testDir, "sub"));
        await File.WriteAllTextAsync(Path.Combine(_testDir, ".gitignore"), "ignored.txt\nbuild/\n*.log\n!keep.log\n");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "sub", ".gitignore"), "*.tmp\n");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "ignored.txt"), "needle");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "build", "gen.txt"), "needle");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "drop.log"), "needle");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "keep.log"), "needle");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "normal.txt"), "needle");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "sub", "a.tmp"), "needle");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "sub", "b.txt"), "needle");
        await File.WriteAllTextAsync(Path.Combine(_testDir, ".env"), "needle");

        var grep = new GrepTool(_testDir);
        var defaultMatches = await grep.Search("needle");
        Assert.Contains("normal.txt", defaultMatches);
        Assert.Contains("keep.log", defaultMatches);
        Assert.Contains("sub/b.txt", defaultMatches.Replace('\\', '/'));
        Assert.DoesNotContain("ignored.txt", defaultMatches);
        Assert.DoesNotContain("build/gen.txt", defaultMatches.Replace('\\', '/'));
        Assert.DoesNotContain("drop.log", defaultMatches);
        Assert.DoesNotContain("a.tmp", defaultMatches);
        Assert.DoesNotContain(".env", defaultMatches);

        var withIgnored = await grep.Search("needle", respectGitIgnore: false, includeHidden: true);
        Assert.Contains("ignored.txt", withIgnored);
        Assert.Contains("drop.log", withIgnored);
        Assert.Contains(".env", withIgnored);

        var glob = new GlobTool(_testDir);
        var globDefault = await glob.Search("*.txt");
        Assert.Contains("normal.txt", globDefault);
        Assert.Contains("sub/b.txt", globDefault.Replace('\\', '/'));
        Assert.DoesNotContain("ignored.txt", globDefault);
        Assert.DoesNotContain("build/gen.txt", globDefault.Replace('\\', '/'));

        var globIgnored = await glob.Search("*.txt", respectGitIgnore: false);
        Assert.Contains("ignored.txt", globIgnored);
        Assert.Contains("build/gen.txt", globIgnored.Replace('\\', '/'));
    }

    [Fact]
    public async Task Search_CappedResults_AreDeterministicAndSorted()
    {
        foreach (var name in new[] { "c.txt", "a.txt", "b.txt" })
            await File.WriteAllTextAsync(Path.Combine(_testDir, name), "hit");

        var grep = new GrepTool(_testDir);
        var grepResult = await grep.Search("hit", maxResults: 2);
        Assert.StartsWith("a.txt:1: hit", grepResult);
        Assert.Contains("b.txt:1: hit", grepResult);
        Assert.DoesNotContain("c.txt", grepResult);

        var glob = new GlobTool(_testDir);
        var globResult = await glob.Search("*.txt", maxResults: 2);
        var lines = globResult.Split('\n');
        Assert.Equal("a.txt", lines[0]);
        Assert.Equal("b.txt", lines[1]);
    }

    [Fact]
    public async Task List_ManyDirectories_StillShowsAtLeastOneFile()
    {
        for (var i = 0; i < 5; i++)
            Directory.CreateDirectory(Path.Combine(_testDir, $"dir{i}"));
        for (var i = 0; i < 3; i++)
            await File.WriteAllTextAsync(Path.Combine(_testDir, $"file{i}.txt"), "x");

        var tool = new ListDirectoryTool(_testDir);
        var result = await tool.List(maxEntries: 3);

        Assert.Contains("file0.txt", result);
        Assert.Contains("3 directories and 2 files omitted", result);
    }

    [Fact]
    public void Dispose()
    {
        if (Directory.Exists(_testDir))
            Directory.Delete(_testDir, true);
    }
}
