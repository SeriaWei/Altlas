using Altlas.Host;
using Xunit;

namespace Altlas.Tests;

[Collection(ProcessGlobalCollection.Name)]
public sealed class McpConfigLocatorTests : IDisposable
{
    private readonly TempDirectory _directory = TempDirectory.Create();
    private readonly string? _originalHome = Environment.GetEnvironmentVariable("ALTLAS_HOME");

    public McpConfigLocatorTests()
    {
        Environment.SetEnvironmentVariable("ALTLAS_HOME", _directory.Path);
        Directory.CreateDirectory(ConfigLocator.UserDirectory());
    }

    [Fact]
    public void Load_ReturnsEmptyWhenNoMcpFilesExist()
    {
        var projectRoot = System.IO.Path.Combine(_directory.Path, "project");
        Directory.CreateDirectory(projectRoot);

        var servers = McpConfigLocator.Load(projectRoot);

        Assert.Empty(servers);
    }

    [Fact]
    public void Load_MergesGlobalAndProjectFilesWithProjectOverride()
    {
        var globalServers = McpConfigLocator.UserMcpConfigPath;
        File.WriteAllText(globalServers, """
            {
              "mcpServers": {
                "global-only": { "command": "global-tool", "args": ["--global"] },
                "shared": { "command": "global-shared", "env": { "FROM_GLOBAL": "yes" } }
              }
            }
            """);

        var projectRoot = System.IO.Path.Combine(_directory.Path, "project");
        Directory.CreateDirectory(projectRoot);
        File.WriteAllText(System.IO.Path.Combine(projectRoot, ".mcp.json"), """
            {
              "mcpServers": {
                "project-only": { "command": "project-tool" },
                "shared": { "command": "project-shared", "args": ["--project"], "startupTimeoutSeconds": 42 }
              }
            }
            """);

        var servers = McpConfigLocator.Load(projectRoot);

        Assert.Equal(3, servers.Count);
        Assert.Equal("global-tool", servers["global-only"].Command);
        Assert.Equal("project-tool", servers["project-only"].Command);
        Assert.Equal("project-shared", servers["shared"].Command);
        Assert.Equal(new[] { "--project" }, servers["shared"].Args);
        Assert.Equal(42, servers["shared"].StartupTimeoutSeconds);
        Assert.Empty(servers["shared"].Env);
    }

    [Fact]
    public void Load_UsesProjectMcpFileAndDoesNotReadMcpServersFromConfigJson()
    {
        var projectRoot = System.IO.Path.Combine(_directory.Path, "project");
        Directory.CreateDirectory(projectRoot);
        File.WriteAllText(System.IO.Path.Combine(projectRoot, "config.json"), """
            { "McpServers": { "wrong-source": { "Command": "must-not-load" } } }
            """);
        File.WriteAllText(System.IO.Path.Combine(projectRoot, ".mcp.json"), """
            { "mcpServers": { "project": { "command": "project-tool" } } }
            """);

        var servers = McpConfigLocator.Load(projectRoot);

        Assert.Single(servers);
        Assert.DoesNotContain("wrong-source", servers.Keys);
        Assert.Equal("project-tool", servers["project"].Command);
    }

    [Fact]
    public void Load_IgnoresMalformedFileAndStillLoadsOtherSources()
    {
        File.WriteAllText(McpConfigLocator.UserMcpConfigPath, "{ not valid json");
        var projectRoot = System.IO.Path.Combine(_directory.Path, "project");
        Directory.CreateDirectory(projectRoot);
        File.WriteAllText(System.IO.Path.Combine(projectRoot, ".mcp.json"), """
            { "mcpServers": { "project": { "command": "project-tool" } } }
            """);

        var servers = McpConfigLocator.Load(projectRoot);

        Assert.Single(servers);
        Assert.Equal("project-tool", servers["project"].Command);
    }

    [Fact]
    public void UserMcpConfigPath_IsSeparateFromUserConfigJson()
    {
        Assert.Equal(
            System.IO.Path.Combine(_directory.Path, ".altlas", "mcp.json"),
            McpConfigLocator.UserMcpConfigPath);
        Assert.NotEqual(ConfigLocator.UserConfigPath, McpConfigLocator.UserMcpConfigPath);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("ALTLAS_HOME", _originalHome);
        _directory.Dispose();
    }
}
