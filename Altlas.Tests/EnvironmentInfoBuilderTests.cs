using Altlas.Core;

namespace Altlas.Tests;

public class EnvironmentInfoBuilderTests
{
    [Fact]
    public void Build_AlwaysContainsRuntimeEnvironmentBlock()
    {
        var dir = Directory.CreateTempSubdirectory("altlas-env-");
        try
        {
            var block = EnvironmentInfoBuilder.Build(dir.FullName);

            Assert.Contains("Runtime Environment", block);
            Assert.Contains("- OS:", block);
            Assert.Contains("- Shell:", block);
            Assert.Contains("- Working directory:", block);
            // Working directory must be reported as an absolute path
            Assert.Contains(dir.FullName, block);
        }
        finally
        {
            Directory.Delete(dir.FullName, recursive: true);
        }
    }

    [Fact]
    public void Build_ReportsCorrectShellForPlatform()
    {
        var block = EnvironmentInfoBuilder.Build(Environment.CurrentDirectory);

        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("PowerShell", block);
            Assert.Contains("Avoid bash syntax", block);
        }
        else
        {
            Assert.Contains("bash", block);
            Assert.Contains("PowerShell cmdlets are not available", block);
        }
    }

    [Fact]
    public void Build_PointsLongRunsAtBackgroundCommands()
    {
        var block = EnvironmentInfoBuilder.Build(Environment.CurrentDirectory);

        Assert.Contains("StartBackgroundCommand", block);
        Assert.Contains("GetBackgroundCommandOutput", block);
    }

    [Fact]
    public void Build_NeverThrowsOnBadDirectory()
    {
        // Should not throw even for an unusable path; falls back gracefully.
        var block = EnvironmentInfoBuilder.Build("::invalid::path::");
        Assert.Contains("Runtime Environment", block);
    }
}
