using Altlas.Core;
using Altlas.Ui;

namespace Altlas.Cli;

/// <summary>
/// Bridges structured tool traffic to the console renderer.
/// </summary>
public sealed class RendererToolObserver : IToolObserver
{
    private readonly IRenderer _renderer;

    public RendererToolObserver(IRenderer renderer)
    {
        _renderer = renderer;
    }

    public void OnCall(ToolCallInfo call) => _renderer.ToolCall(call.ToolName, call.ArgumentSummary);

    public void OnResult(ToolResultInfo result) =>
        _renderer.ToolResult(result.ToolName, result.Summary, result.Elapsed, result.Outcome);
}