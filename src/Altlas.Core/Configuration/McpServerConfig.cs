namespace Altlas.Core.Configuration;

/// <summary>Configuration for a local stdio MCP server process.</summary>
public sealed class McpServerConfig
{
    /// <summary>Whether this server is started. Defaults to true when configured.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Executable or command used to launch the server.</summary>
    public string Command { get; set; } = string.Empty;

    /// <summary>Arguments passed to the server executable.</summary>
    public List<string> Args { get; set; } = new();

    /// <summary>Maximum seconds allowed to start and discover tools; clamped to 1–3600.</summary>
    public int StartupTimeoutSeconds { get; set; } = 30;

    /// <summary>Environment variables added to or overriding the inherited environment.</summary>
    public Dictionary<string, string> Env { get; set; } = new();

    /// <summary>
    /// Optional server process working directory. Relative paths are resolved against
    /// the runtime's configured working directory.
    /// </summary>
    public string? WorkingDirectory { get; set; }

    /// <summary>
    /// Optional allowlist of server-side tool names. Null or empty exposes all tools.
    /// </summary>
    public List<string>? AllowedTools { get; set; }
}
