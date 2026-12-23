using System.Text;
using Altlas.Tools;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Reading auto-detects a byte-order mark, so writing must preserve it. Without that,
/// editing a UTF-8-with-BOM file silently strips the BOM and editing a UTF-16 file
/// silently re-encodes it as UTF-8 — the user sees "success" and the file is damaged.
/// </summary>
public class FileEncodingPreservationTests
{
    private readonly string _testDir;

    public FileEncodingPreservationTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "altlas_enc_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_testDir);
    }

    private static readonly byte[] Utf8Bom = { 0xEF, 0xBB, 0xBF };

    private string WriteFile(string name, string content, Encoding encoding)
    {
        var path = Path.Combine(_testDir, name);
        File.WriteAllText(path, content, encoding);
        return path;
    }

    private static bool StartsWith(byte[] bytes, byte[] prefix)
        => bytes.Length >= prefix.Length && bytes.AsSpan(0, prefix.Length).SequenceEqual(prefix);

    // ---------------------------------------------------------------- EditFile

    [Fact]
    public async Task Edit_PreservesUtf8Bom()
    {
        var path = WriteFile("bom.txt", "alpha\nbeta\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Assert.True(StartsWith(File.ReadAllBytes(path), Utf8Bom));

        var result = await new EditFileTool(_testDir).Edit("bom.txt", "beta", "gamma");

        Assert.Contains("[OK]", result);
        var bytes = File.ReadAllBytes(path);
        Assert.True(StartsWith(bytes, Utf8Bom), $"BOM stripped; first bytes: {Convert.ToHexString(bytes[..3])}");
        Assert.Equal("alpha\ngamma\n", Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));
    }

    [Fact]
    public async Task Edit_PreservesUtf16Encoding()
    {
        var path = WriteFile("utf16.txt", "alpha\nbeta\n", Encoding.Unicode);

        var result = await new EditFileTool(_testDir).Edit("utf16.txt", "beta", "gamma");

        Assert.Contains("[OK]", result);
        var bytes = File.ReadAllBytes(path);
        Assert.True(StartsWith(bytes, new byte[] { 0xFF, 0xFE }), "UTF-16 LE BOM lost");
        Assert.Equal("alpha\ngamma\n", File.ReadAllText(path));
    }

    [Fact]
    public async Task Edit_PlainUtf8_StaysWithoutBom()
    {
        var path = WriteFile("plain.txt", "alpha\nbeta\n", new UTF8Encoding(false));

        await new EditFileTool(_testDir).Edit("plain.txt", "beta", "gamma");

        var bytes = File.ReadAllBytes(path);
        Assert.False(StartsWith(bytes, Utf8Bom), "a BOM was introduced into a BOM-less file");
        Assert.Equal("alpha\ngamma\n", Encoding.UTF8.GetString(bytes));
    }

    // ---------------------------------------------------------------- WriteFile

    [Fact]
    public async Task Write_PreservesUtf16EncodingOfExistingFile()
    {
        var path = WriteFile("utf16.txt", "old", Encoding.Unicode);

        await new WriteFileTool(_testDir).Write("utf16.txt", "new content");

        var bytes = File.ReadAllBytes(path);
        Assert.True(StartsWith(bytes, new byte[] { 0xFF, 0xFE }), "UTF-16 LE BOM lost");
        Assert.Equal("new content", File.ReadAllText(path));
    }

    [Fact]
    public async Task Write_PreservesUtf8Bom()
    {
        var path = WriteFile("bom.txt", "old", new UTF8Encoding(true));

        await new WriteFileTool(_testDir).Write("bom.txt", "new content");

        var bytes = File.ReadAllBytes(path);
        Assert.True(StartsWith(bytes, Utf8Bom), "BOM stripped");
        Assert.Equal("new content", Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));
    }

    [Fact]
    public async Task Write_NewFile_UsesUtf8WithoutBom()
    {
        await new WriteFileTool(_testDir).Write("brand-new.txt", "content");

        var bytes = File.ReadAllBytes(Path.Combine(_testDir, "brand-new.txt"));
        Assert.False(StartsWith(bytes, Utf8Bom));
        Assert.Equal("content", Encoding.UTF8.GetString(bytes));
    }

    // ---------------------------------------------------------------- FilePatch

    [Fact]
    public async Task Patch_PreservesUtf16Encoding()
    {
        var path = WriteFile("utf16.txt", "a\nb\nc\n", Encoding.Unicode);

        await new FilePatchTool(_testDir).Patch("utf16.txt", 2, 2, "X");

        var bytes = File.ReadAllBytes(path);
        Assert.True(StartsWith(bytes, new byte[] { 0xFF, 0xFE }), "UTF-16 LE BOM lost");
        Assert.Equal("a\nX\nc\n", File.ReadAllText(path));
    }
}
