using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// One tool invocation: the arguments the model supplied plus the call's cancellation token.
/// </summary>
public sealed class ToolInvocation
{
    public required ToolCallArguments Arguments { get; init; }

    public CancellationToken CancellationToken { get; init; }

    public static ToolInvocation From(AIFunctionArguments? arguments, CancellationToken ct = default) =>
        new()
        {
            Arguments = ToolCallArguments.From(arguments),
            CancellationToken = ct,
        };

    public AIFunctionArguments? ToFunctionArguments()
    {
        if (Arguments.Count == 0)
            return null;

        var result = new AIFunctionArguments();
        foreach (var (key, value) in Arguments)
            result[key] = value;

        return result;
    }
}
