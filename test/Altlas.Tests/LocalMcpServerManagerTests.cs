using Altlas.Core.Configuration;
using Altlas.Host;
using Xunit;

namespace Altlas.Tests;

public sealed class LocalMcpServerManagerTests
{
    [Fact]
    public async Task Connect_WithNoServers_ReturnsEmptyManager()
    {
        using var manager = LocalMcpServerManager.Connect(null, Environment.CurrentDirectory);
        await manager.Completion;

        Assert.Empty(manager.Tools);
    }

    [Fact]
    public async Task Connect_SkipsDisabledServers()
    {
        var servers = new Dictionary<string, McpServerConfig>
        {
            ["disabled"] = new() { Enabled = false, Command = "this-command-must-not-run" },
        };

        using var manager = LocalMcpServerManager.Connect(servers, Environment.CurrentDirectory);
        await manager.Completion;

        Assert.Empty(manager.Tools);
    }

    [Fact]
    public async Task Connect_SkipsServerWithoutCommand()
    {
        var servers = new Dictionary<string, McpServerConfig>
        {
            ["missing-command"] = new(),
        };

        using var manager = LocalMcpServerManager.Connect(servers, Environment.CurrentDirectory);
        await manager.Completion;

        Assert.Empty(manager.Tools);
    }

    [Fact]
    public async Task Connect_SkipsUnavailableServerInsteadOfFailingStartup()
    {
        var command = $"altlas-missing-mcp-{Guid.NewGuid():N}";
        var servers = new Dictionary<string, McpServerConfig>
        {
            ["unavailable"] = new()
            {
                Command = command,
                StartupTimeoutSeconds = 1,
            },
        };

        using var manager = LocalMcpServerManager.Connect(servers, Environment.CurrentDirectory);
        await manager.Completion;

        Assert.Empty(manager.Tools);
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var manager = LocalMcpServerManager.Connect(null, Environment.CurrentDirectory);

        manager.Dispose();
        manager.Dispose();

        Assert.Empty(manager.Tools);
    }
}
