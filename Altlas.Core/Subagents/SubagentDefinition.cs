namespace Altlas.Core.Subagents;

/// <summary>
/// Definition of a subagent: a specialized agent that the main agent can delegate a
/// self-contained task to. Each subagent runs in its own fresh session (isolated
/// context) and returns only its final result to the main conversation.
/// </summary>
public sealed class SubagentDefinition
{
    /// <summary>
    /// Unique name the main agent uses to select this subagent (e.g. "explorer").
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// One-line description of what this subagent is good at. The main agent reads
    /// this to decide when to delegate.
    /// </summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// System instructions for the subagent. Prepended to the task prompt.
    /// </summary>
    public string Instructions { get; set; } = string.Empty;

    /// <summary>
    /// Model reference ("provider:model" or "model") for this subagent.
    /// Null or empty = inherit the main session's model.
    /// </summary>
    public string? Model { get; set; }

    /// <summary>
    /// Whitelist of tool names this subagent may use. Null or empty = all tools.
    /// </summary>
    public List<string>? AllowedTools { get; set; }

    /// <summary>
    /// Maximum number of agent turns the subagent may run before being stopped.
    /// Default 25. Prevents runaway delegation loops.
    /// </summary>
    public int MaxTurns { get; set; } = 25;

    /// <summary>
    /// Whether this subagent may itself spawn subagents. Default false to prevent
    /// recursive delegation.
    /// </summary>
    public bool AllowNestedSubagents { get; set; }

    /// <summary>
    /// Maximum characters of the subagent's final result returned to the main agent.
    /// Default 16000. Longer results are truncated.
    /// </summary>
    public int MaxResultChars { get; set; } = 16_000;
}

/// <summary>
/// The outcome of a subagent run.
/// </summary>
/// <param name="AgentName">Name of the subagent that ran.</param>
/// <param name="Result">Final assistant text (truncated to the subagent's limit).</param>
/// <param name="Turns">Number of agent turns the subagent ran.</param>
/// <param name="ToolCalls">Total tool invocations performed by the subagent.</param>
/// <param name="Elapsed">Wall-clock duration.</param>
/// <param name="Cancelled">True when the run was interrupted.</param>
/// <param name="Truncated">True when the result was cut to fit MaxResultChars.</param>
public sealed record SubagentResult(
    string AgentName,
    string Result,
    int Turns,
    int ToolCalls,
    TimeSpan Elapsed,
    bool Cancelled,
    bool Truncated);