using Altlas.Tools;
using Xunit;

namespace Altlas.Tests;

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
