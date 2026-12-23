using System.Text.Json;
using Altlas.Core;
using Altlas.Core.Configuration;

namespace Altlas.Tests;

[Collection(ProcessGlobalCollection.Name)]
public sealed class RuntimeMcpTests : IDisposable
{
    private readonly TempDirectory _dir = TempDirectory.Create();
    private readonly string? _originalHome = Environment.GetEnvironmentVariable("ALTLAS_HOME");

    public RuntimeMcpTests()
    {
        Environment.SetEnvironmentVariable("ALTLAS_HOME", _dir.Path);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("ALTLAS_HOME", _originalHome);
        _dir.Dispose();
    }

    [Fact]
    public async Task SlowDiscovery_DoesNotBlockStartupOrFirstTurn_ThenAddsTools()
    {
        using var endpoint = new FakeOpenAiEndpoint(0, "{}", "{}") { Streaming = true };
        endpoint.Start();
        var config = new AppConfig { DefaultModel = "test:model" };
        config.Providers["test"] = new ProviderConfig
        {
            BaseUrl = endpoint.Url, ApiKey = "test", Models = [new ModelEntry { Id = "model" }],
        };
        var servers = new Dictionary<string, McpServerConfig>
        {
            ["unavailable"] = new() { Command = $"altlas-missing-mcp-{Guid.NewGuid():N}" },
            ["slow"] = GatedServer(),
        };
        File.WriteAllText(Path.Combine(_dir.Path, ".mcp.json"), JsonSerializer.Serialize(new { mcpServers = servers }));

        using var runtime = new AgentRuntime(config, new ConfigLocation("test.json", "test"),
            new CredentialResolution([], UserAuthStore.Load("missing-test-auth.json")),
            _dir.Path, store: new SessionStore(_dir.Path));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!File.Exists(Path.Combine(_dir.Path, "waiting")))
            await Task.Delay(20, deadline.Token);

        var initialTools = runtime.Tools;
        Assert.Contains(initialTools, tool => tool.Name == "ReadFile");
        Assert.Empty(runtime.McpTools);
        Assert.Equal("ok", await runtime.Engine.RunAsync("first", deadline.Token));
        Assert.True(runtime.IsMcpLoading);
        var initialOverhead = runtime.Session.FixedOverheadTokens;

        File.WriteAllText(Path.Combine(_dir.Path, "release"), "");
        while (runtime.IsMcpLoading)
            await Task.Delay(20, deadline.Token);

        Assert.Equal("mcp_slow_echo", Assert.Single(runtime.McpTools).ToolName);
        Assert.Single(runtime.Tools, tool => tool.Name == "mcp_slow_echo");
        Assert.DoesNotContain(initialTools, tool => tool.Name == "mcp_slow_echo");
        Assert.Equal("ok", await runtime.Engine.RunAsync("second", deadline.Token));
        Assert.True(runtime.Session.FixedOverheadTokens > initialOverhead);
    }

    [Fact]
    public async Task Dispose_CancelsPendingHandshakeInsteadOfWaitingForStartupTimeout()
    {
        using var manager = LocalMcpServerManager.Connect(
            new Dictionary<string, McpServerConfig> { ["slow"] = GatedServer() }, _dir.Path);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!manager.Completion.IsCompleted && !File.Exists(Path.Combine(_dir.Path, "waiting")))
            await Task.Delay(20, deadline.Token);

        Assert.False(manager.Completion.IsCompleted);
        await Task.Run(manager.Dispose).WaitAsync(deadline.Token);
        Assert.True(manager.Completion.IsCompleted);
        Assert.Empty(manager.Tools);
    }

    // Hold the initialize response until the test explicitly releases it. This
    // exercises the real stdio transport without relying on machine startup speed.
    private static McpServerConfig GatedServer() => new()
    {
        Command = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")
            : "/bin/sh",
        Args = OperatingSystem.IsWindows()
            ? ["-NoProfile", "-NonInteractive", "-Command", """
                function Reply($result) {
                    $request = [Console]::ReadLine() | ConvertFrom-Json;
                    @{ jsonrpc = '2.0'; id = $request.id; result = ($result | ConvertFrom-Json) } | ConvertTo-Json -Depth 8 -Compress
                };
                New-Item waiting -ItemType File | Out-Null;
                while (!(Test-Path release)) { Start-Sleep -Milliseconds 20 };
                Reply $env:INIT_RESULT;
                [void][Console]::ReadLine();
                Reply $env:TOOLS_RESULT;
                [void][Console]::ReadLine()
                """.ReplaceLineEndings(" ")]
            : ["-c", """
                reply() {
                    IFS= read -r request
                    id=$(printf '%s' "$request" | sed -E 's/.*"id":([^,}]+).*/\1/')
                    printf '{"jsonrpc":"2.0","id":%s,"result":%s}\n' "$id" "$1"
                }
                touch waiting
                while [ ! -f release ]; do sleep 0.02; done
                reply "$INIT_RESULT"
                read -r notification
                reply "$TOOLS_RESULT"
                read -r done
                """],
        Env =
        {
            ["INIT_RESULT"] = """{"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"test","version":"1"}}""",
            ["TOOLS_RESULT"] = """{"tools":[{"name":"echo","description":"Echo","inputSchema":{"type":"object"}}]}""",
        },
    };
}
