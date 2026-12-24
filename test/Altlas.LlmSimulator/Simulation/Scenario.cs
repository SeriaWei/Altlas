using Altlas.LlmSimulator.Protocol;

namespace Altlas.LlmSimulator.Simulation;

/// <summary>What the simulated model does for one request. Built by a scenario, rendered by the simulator.</summary>
public sealed record ResponsePlan
{
    public string Reasoning { get; init; } = "";

    public string Text { get; init; } = "";

    public string Refusal { get; init; } = "";

    public IReadOnlyList<PlannedToolCall> ToolCalls { get; init; } = [];

    /// <summary>Output cap used when the request sends none. Reaching it finishes the reply with "length".</summary>
    public int? DefaultMaxOutputTokens { get; init; }

    /// <summary>Replaces the reply with an HTTP error before any output is produced.</summary>
    public HttpFault? HttpError { get; init; }

    /// <summary>Breaks an otherwise successful stream after a number of token pieces.</summary>
    public StreamFault? StreamError { get; init; }

    /// <summary>Delay before the first byte, simulating a slow time-to-first-token.</summary>
    public int InitialDelayMs { get; init; }
}

public sealed record PlannedToolCall(string Name, string Arguments);

public sealed record HttpFault(int Status, string Type, string Code, string Message, int? RetryAfterSeconds);

/// <summary>Stops a stream after <paramref name="AfterPieces"/> token pieces, either dropping the connection or sending an error event.</summary>
public sealed record StreamFault(int AfterPieces, bool Abort, string Message = "");

/// <summary>Everything a scenario may look at when it decides what to answer.</summary>
public sealed record ScenarioContext(SimRequest Request, IReadOnlyDictionary<string, string> Parameters, int Attempt)
{
    public IReadOnlyList<SimTool> Tools => Request.Tools;

    /// <summary>True when the conversation ends with a tool result, i.e. the model is answering after a tool ran.</summary>
    public bool HasToolResult => Request.Messages.Count > 0 && Request.Messages[^1].Role == SimRole.Tool;

    public string? LatestToolResult => Request.Messages.LastOrDefault(m => m.Role == SimRole.Tool)?.Text;

    /// <summary>Reads an integer directive parameter such as <c>fails=4</c>, or <paramref name="fallback"/>.</summary>
    public int IntParameter(string name, int fallback) =>
        Parameters.TryGetValue(name, out var value) && int.TryParse(value, out var number) ? number : fallback;
}

public sealed record Scenario(string Name, string Description, Func<ScenarioContext, ResponsePlan> Build);

/// <summary>Creates item and call identifiers in the shape real APIs use.</summary>
public static class Ids
{
    public static string New(string prefix) => prefix + Guid.NewGuid().ToString("N")[..24];
}
