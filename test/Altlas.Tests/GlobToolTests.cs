using Altlas.Tools;
using Xunit;

namespace Altlas.Tests;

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
