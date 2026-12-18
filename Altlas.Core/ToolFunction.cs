using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// Adapts an <see cref="ITool"/> to the Microsoft Agent Framework's <see cref="AIFunction"/>
/// so it can be placed in <c>ChatOptions.Tools</c> and invoked by the function-calling loop.
/// </summary>
internal sealed class ToolFunction : AIFunction
{
    private readonly ITool _tool;

    public ToolFunction(ITool tool) => _tool = tool;

    public override string Name => _tool.Name;

    public override string Description => _tool.Description;

    public override JsonElement JsonSchema => _tool.JsonSchema;

    protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken ct)
        => _tool.ExecuteAsync(ToolInvocation.From(arguments, ct), ct);
}
