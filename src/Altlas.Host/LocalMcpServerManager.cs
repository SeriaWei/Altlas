using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Core.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;

namespace Altlas.Host;

/// <summary>Metadata about an MCP tool successfully registered with the agent.</summary>
public sealed record LoadedMcpTool(string ServerName, string OriginalName, string ToolName, string Description);

/// <summary>
/// Owns local stdio MCP clients for one runtime and exposes their discovered tools
/// through Altlas's normal <see cref="ITool"/> invocation and logging pipeline.
/// </summary>
public sealed class LocalMcpServerManager : IDisposable
{
    private const int MaxToolNameLength = 64;
    private readonly List<object> _clients = new();
    private readonly List<ITool> _tools = new();
    private readonly List<LoadedMcpTool> _loadedTools = new();
    private bool _disposed;

    private LocalMcpServerManager() { }

    public IReadOnlyList<ITool> Tools => _tools;

    public IReadOnlyList<LoadedMcpTool> LoadedTools => _loadedTools;

    /// <summary>
    /// Starts each enabled configured server, discovers its tools, and continues past
    /// individual server failures so one unavailable integration does not prevent startup.
    /// </summary>
    public static LocalMcpServerManager Connect(
        IReadOnlyDictionary<string, McpServerConfig>? servers,
        string defaultWorkingDirectory)
    {
        var manager = new LocalMcpServerManager();
        if (servers is null || servers.Count == 0)
            return manager;

        var registeredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (serverName, config) in servers)
        {
            if (config is null || !config.Enabled)
                continue;

            if (string.IsNullOrWhiteSpace(config.Command))
            {
                Log.Warning("mcp", $"Local MCP server '{serverName}' has no command; skipping");
                continue;
            }

            McpClient? client = null;
            StdioClientTransport? transport = null;
            try
            {
                var startupTimeout = TimeSpan.FromSeconds(Math.Clamp(config.StartupTimeoutSeconds, 1, 3600));
                using var startupCancellation = new CancellationTokenSource(startupTimeout);
                var unresolved = new List<string>();
                var command = SecretResolver.Expand(config.Command, unresolved: unresolved);
                var args = config.Args.Select(arg => SecretResolver.Expand(arg, unresolved: unresolved)).ToArray();
                IDictionary<string, string?> environment = new Dictionary<string, string?>(
                    StringComparer.OrdinalIgnoreCase);
                foreach (var (key, value) in config.Env)
                {
                    environment[SecretResolver.Expand(key, unresolved: unresolved)] =
                        SecretResolver.Expand(value, unresolved: unresolved);
                }
                var configuredWorkingDirectory = string.IsNullOrWhiteSpace(config.WorkingDirectory)
                    ? defaultWorkingDirectory
                    : config.WorkingDirectory;
                var processWorkingDirectory = Path.GetFullPath(configuredWorkingDirectory, defaultWorkingDirectory);

                if (unresolved.Count > 0)
                {
                    Log.Warning("mcp",
                        $"Local MCP server '{serverName}' has unresolved environment variable(s): " +
                        string.Join(", ", unresolved.Distinct(StringComparer.Ordinal)) + "; skipping");
                    continue;
                }

                transport = new StdioClientTransport(new StdioClientTransportOptions
                {
                    Name = serverName,
                    Command = command,
                    Arguments = args,
                    WorkingDirectory = processWorkingDirectory,
                    EnvironmentVariables = environment,
                }, NullLoggerFactory.Instance);

                client = McpClient.CreateAsync(
                        transport,
                        new McpClientOptions { InitializationTimeout = startupTimeout },
                        NullLoggerFactory.Instance,
                        startupCancellation.Token)
                    .GetAwaiter().GetResult();
                transport = null; // The MCP client owns the transport from this point.

                var discoveredTools = client.ListToolsAsync(cancellationToken: startupCancellation.Token)
                    .GetAwaiter().GetResult();
                manager._clients.Add(client);
                client = null; // Ownership has transferred to the manager.
                transport = null; // The MCP client owns its transport.

                var allowlist = config.AllowedTools is { Count: > 0 }
                    ? new HashSet<string>(config.AllowedTools, StringComparer.OrdinalIgnoreCase)
                    : null;
                var registeredForServer = 0;
                foreach (var mcpTool in discoveredTools)
                {
                    if (allowlist is not null && !allowlist.Contains(mcpTool.Name))
                        continue;

                    var modelToolName = CreateToolName(serverName, mcpTool.Name);
                    if (!registeredNames.Add(modelToolName))
                    {
                        Log.Warning("mcp",
                            $"Local MCP tool '{serverName}/{mcpTool.Name}' maps to duplicate tool name " +
                            $"'{modelToolName}'; skipping");
                        continue;
                    }

                    // MCP tools are AIFunctions. Wrapping their namespaced view preserves the
                    // original schema and invocation while routing calls through ToolCallLogger.
                    manager._tools.Add(new FunctionTool(mcpTool.WithName(modelToolName)));
                    manager._loadedTools.Add(new LoadedMcpTool(
                        serverName, mcpTool.Name, modelToolName, mcpTool.Description ?? string.Empty));
                    registeredForServer++;
                }

                Log.Info("mcp",
                    $"Connected local MCP server '{serverName}': {registeredForServer} tool(s) registered");
            }
            catch (Exception ex)
            {
                DisposeResource(client);
                DisposeResource(transport);
                Log.Warning("mcp", $"Could not connect to local MCP server '{serverName}'; skipping", ex);
            }
        }

        return manager;
    }

    /// <summary>Creates the stable model-facing name used for a server tool.</summary>
    internal static string CreateToolName(string serverName, string toolName)
    {
        var prefix = $"mcp_{Sanitize(serverName)}_";
        var safeToolName = Sanitize(toolName);
        var remainingLength = Math.Max(1, MaxToolNameLength - prefix.Length);
        if (prefix.Length >= MaxToolNameLength)
            prefix = prefix[..(MaxToolNameLength - 1)];
        if (safeToolName.Length > remainingLength)
            safeToolName = safeToolName[..remainingLength];
        return prefix + safeToolName;
    }

    private static string Sanitize(string value)
    {
        var chars = value.Select(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_').ToArray();
        return chars.Length == 0 ? "tool" : new string(chars);
    }

    private static void DisposeResource(object? resource)
    {
        try
        {
            switch (resource)
            {
                case IAsyncDisposable asyncDisposable:
                    asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Warning("mcp", "Error while disposing an MCP connection", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        for (var i = _clients.Count - 1; i >= 0; i--)
            DisposeResource(_clients[i]);
        _clients.Clear();
        _tools.Clear();
        _loadedTools.Clear();
    }
}
