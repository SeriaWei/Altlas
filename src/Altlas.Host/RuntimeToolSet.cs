using Altlas.Core;

namespace Altlas.Host;

/// <summary>
/// The tools a runtime exposes: the fixed built-ins plus whatever local MCP servers have
/// discovered so far. Owns the MCP manager, so tool aggregation, live-progress lookup and
/// shutdown all live in one place instead of being spread across <see cref="AgentRuntime"/>.
/// </summary>
public sealed class RuntimeToolSet : IDisposable
{
    private readonly IList<ITool> _builtIn;
    private readonly LocalMcpServerManager _mcp;

    public RuntimeToolSet(IList<ITool> builtIn, LocalMcpServerManager mcp)
    {
        _builtIn = builtIn;
        _mcp = mcp;
    }

    /// <summary>The built-in tools, without the dynamic MCP ones.</summary>
    public IList<ITool> BuiltIn => _builtIn;

    /// <summary>Tools discovered from local MCP servers so far.</summary>
    public IReadOnlyList<ITool> Mcp => _mcp.Tools;

    /// <summary>The built-ins plus a snapshot of the MCP tools available now.</summary>
    public IList<ITool> All => _mcp.Tools is { Count: > 0 } mcp
        ? [.. _builtIn, .. mcp]
        : _builtIn;

    /// <summary>True until every configured MCP server has finished discovery.</summary>
    public bool IsMcpLoading => !_mcp.Completion.IsCompleted;

    /// <summary>Local MCP tools successfully discovered and registered.</summary>
    public IReadOnlyList<LoadedMcpTool> LoadedMcpTools => _mcp.LoadedTools;

    /// <summary>Looks up a tool's declared live-progress policy by model-visible name.</summary>
    public ToolProgressSpec? ResolveProgress(string toolName)
    {
        foreach (var tool in _builtIn.Concat(_mcp.Tools))
        {
            if (string.Equals(tool.Name, toolName, StringComparison.OrdinalIgnoreCase))
                return tool.Progress;
        }

        return null;
    }

    public void Dispose() => _mcp.Dispose();
}
