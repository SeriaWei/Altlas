using System.Text.Json;
using Altlas.Core.Configuration;
using Altlas.Core.Logging;

namespace Altlas.Host;

/// <summary>Loads global and project-specific local MCP server configuration.</summary>
public static class McpConfigLocator
{
    private const string ProjectConfigFileName = ".mcp.json";
    private const string UserConfigFileName = "mcp.json";

    /// <summary>Path to the user-wide MCP configuration file.</summary>
    public static string UserMcpConfigPath => Path.Combine(ConfigLocator.UserDirectory(), UserConfigFileName);

    /// <summary>
    /// Loads <c>~/.altlas/mcp.json</c> followed by <c>.mcp.json</c> from the project root.
    /// A project entry replaces the entire global entry with the same server name.
    /// </summary>
    public static Dictionary<string, McpServerConfig> Load(string projectRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);

        var servers = new Dictionary<string, McpServerConfig>(StringComparer.OrdinalIgnoreCase);
        MergeFile(servers, UserMcpConfigPath);

        var projectConfigPath = Path.Combine(Path.GetFullPath(projectRoot), ProjectConfigFileName);
        MergeFile(servers, projectConfigPath);

        return servers;
    }

    private static void MergeFile(Dictionary<string, McpServerConfig> target, string path)
    {
        if (!File.Exists(path))
            return;

        try
        {
            var json = File.ReadAllText(path);
            var fileConfig = JsonSerializer.Deserialize<McpServerFileConfig>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            });

            if (fileConfig?.McpServers is null)
            {
                Log.Warning("mcp", $"MCP config '{path}' does not contain an object named 'mcpServers'; ignoring it");
                return;
            }

            foreach (var (name, server) in fileConfig.McpServers)
            {
                if (server is null)
                {
                    Log.Warning("mcp", $"MCP server '{name}' in '{path}' is null; ignoring it");
                    continue;
                }

                target[name] = server;
            }

            Log.Info("mcp", $"Loaded {fileConfig.McpServers.Count} MCP server(s) from '{path}'");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warning("mcp", $"Could not load MCP config '{path}'; ignoring it", ex);
        }
    }

}
