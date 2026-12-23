namespace Altlas.Core.Configuration;

/// <summary>
/// Root document shape for a standalone <c>mcp.json</c> file.
/// This is intentionally separate from <see cref="AppConfig"/>.
/// </summary>
public sealed class McpServerFileConfig
{
    /// <summary>Local MCP servers keyed by their configured name.</summary>
    public Dictionary<string, McpServerConfig> McpServers { get; set; } = new();
}
