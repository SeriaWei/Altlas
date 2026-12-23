using Altlas.Tools;
using Xunit;

namespace Altlas.Tests;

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
