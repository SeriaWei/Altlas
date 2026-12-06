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

    public void OnResult(ToolResultInfo result)
    {
        // Tools that suppress their own output (read/write on success) report an empty
        // summary; don't spend a line on a bare "✓ ToolName (2ms)" for them. Errors and
        // tools with something to say still render normally.
        if (string.IsNullOrEmpty(result.Summary) && result.Outcome == ToolOutcome.Success)
            return;

        _renderer.ToolResult(result.ToolName, result.Summary, result.Elapsed, result.Outcome);
    }
}