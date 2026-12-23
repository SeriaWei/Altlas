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
    private readonly CancellationTokenSource _shutdown = new();
    private readonly List<McpClient> _clients = new();
    private int _disposed;

    // Only the discovery worker writes. Publish a whole server at a time so readers
    // can keep enumerating an earlier snapshot, even during shutdown.
    private sealed record ToolSnapshot(IReadOnlyList<ITool> Tools, IReadOnlyList<LoadedMcpTool> LoadedTools);
    private volatile ToolSnapshot _snapshot = new([], []);

    private LocalMcpServerManager(
        Func<IReadOnlyDictionary<string, McpServerConfig>?> loadServers,
        string defaultWorkingDirectory)
    {
        // Config file I/O and the synchronous part of starting a process must also
        // stay off the caller's thread, not just the MCP handshake and tools/list.
        Completion = Task.Run(async () =>
        {
            try
            {
                if (!_shutdown.IsCancellationRequested && loadServers() is { Count: > 0 } servers)
                    await ConnectAsync(servers, defaultWorkingDirectory, _shutdown.Token);
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Log.Warning("mcp", "Could not load local MCP servers", ex);
            }
        });
    }

    public IReadOnlyList<ITool> Tools => _snapshot.Tools;

    public IReadOnlyList<LoadedMcpTool> LoadedTools => _snapshot.LoadedTools;

    /// <summary>Completes when discovery finishes. Neither startup nor a turn waits for it.</summary>
    public Task Completion { get; }

    internal static LocalMcpServerManager Connect(string projectRoot) =>
        new(() => McpConfigLocator.Load(projectRoot), projectRoot);

    /// <summary>Starts discovery in the background and returns immediately.</summary>
    public static LocalMcpServerManager Connect(
        IReadOnlyDictionary<string, McpServerConfig>? servers,
        string defaultWorkingDirectory) => new(() => servers, defaultWorkingDirectory);

    private async Task ConnectAsync(
        IReadOnlyDictionary<string, McpServerConfig> servers,
        string defaultWorkingDirectory,
        CancellationToken ct)
    {
        var registeredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (serverName, config) in servers)
        {
            ct.ThrowIfCancellationRequested();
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
                using var startupCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
                startupCancellation.CancelAfter(startupTimeout);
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

                client = await McpClient.CreateAsync(
                    transport,
                    new McpClientOptions { InitializationTimeout = startupTimeout },
                    NullLoggerFactory.Instance,
                    startupCancellation.Token);
                transport = null; // The MCP client owns the transport from this point.

                var discoveredTools = await client.ListToolsAsync(cancellationToken: startupCancellation.Token);
                var allowlist = config.AllowedTools is { Count: > 0 }
                    ? new HashSet<string>(config.AllowedTools, StringComparer.OrdinalIgnoreCase)
                    : null;
                var tools = new List<ITool>();
                var loadedTools = new List<LoadedMcpTool>();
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
                    tools.Add(new FunctionTool(mcpTool.WithName(modelToolName)));
                    loadedTools.Add(new LoadedMcpTool(
                        serverName, mcpTool.Name, modelToolName, mcpTool.Description ?? string.Empty));
                }

                ct.ThrowIfCancellationRequested();
                _clients.Add(client);
                client = null; // Ownership has transferred to the manager.
                if (tools.Count > 0)
                    _snapshot = new([.. _snapshot.Tools, .. tools], [.. _snapshot.LoadedTools, .. loadedTools]);

                Log.Info("mcp",
                    $"Connected local MCP server '{serverName}': {tools.Count} tool(s) registered");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log.Warning("mcp", $"Could not connect to local MCP server '{serverName}'; skipping", ex);
            }
            finally
            {
                await DisposeResourceAsync(client);
                await DisposeResourceAsync(transport);
            }
        }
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

    private static async ValueTask DisposeResourceAsync(object? resource)
    {
        try
        {
            switch (resource)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // Cancel any pending handshake/list request before taking ownership of
        // the worker's clients. Nothing can publish another snapshot after this.
        _shutdown.Cancel();
        Completion.GetAwaiter().GetResult();
        _shutdown.Dispose();
        _snapshot = new([], []);
        for (var i = _clients.Count - 1; i >= 0; i--)
            DisposeResourceAsync(_clients[i]).AsTask().GetAwaiter().GetResult();
        _clients.Clear();
    }
}
