using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// Wraps an existing <see cref="AIFunction"/> as an <see cref="ITool"/> with generic
/// display formatting. Useful for custom or test tools defined directly as delegates.
/// </summary>
public sealed class FunctionTool : ITool
{
    private readonly AIFunction _function;

    public FunctionTool(AIFunction function, ToolCapabilities? capabilities = null)
    {
        _function = function ?? throw new ArgumentNullException(nameof(function));
        Capabilities = capabilities ?? ToolCapabilities.ReadOnly;
    }

    public string Name => _function.Name;

    public ToolCapabilities Capabilities { get; }

    public string Description => _function.Description ?? string.Empty;

    public JsonElement JsonSchema => _function.JsonSchema;

    public string FormatCall(ToolCallArguments arguments) => ToolDisplay.Generic(arguments);

    public string FormatResult(object? result) => ToolDisplay.SummarizeResult(result);

    public async ValueTask<object?> ExecuteAsync(ToolInvocation invocation, CancellationToken ct = default)
    {
        var token = invocation.CancellationToken == default ? ct : invocation.CancellationToken;
        return await _function.InvokeAsync(invocation.ToFunctionArguments(), token);
    }
}
