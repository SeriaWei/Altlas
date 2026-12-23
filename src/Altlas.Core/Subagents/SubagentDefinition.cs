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
    /// System instructions for the subagent. Appended after the shared environment block.
    /// </summary>
    public string Instructions { get; set; } = string.Empty;

    /// <summary>
    /// Model reference ("provider:model" or "model") for this subagent.
    /// Null or empty = inherit the main session's model.
    /// </summary>
    public string? Model { get; set; }

    /// <summary>
    /// Whitelist of tool names this subagent may use. Null or empty = all tools.
    /// Subagent tools are always excluded to prevent recursion.
    /// </summary>
    public List<string>? AllowedTools { get; set; }

    /// <summary>
    /// Maximum number of agent turns (LLM round trips) the subagent may run before
    /// being stopped. Default 100. Prevents runaway delegation loops.
    /// </summary>
    public int MaxTurns { get; set; } = SubagentRunner.DefaultMaxTurns;

    /// <summary>
    /// Maximum wall-clock seconds a subagent may run before it is cancelled.
    /// Zero or negative disables the timeout. Default 600 (10 minutes).
    /// </summary>
    public int TimeoutSeconds { get; set; } = SubagentRunner.DefaultTimeoutSeconds;

    /// <summary>
    /// Maximum characters of the subagent's final result returned to the main agent.
    /// Default 16000. Longer results are truncated at a text-element boundary.
    /// </summary>
    public int MaxResultChars { get; set; } = SubagentRunner.DefaultMaxResultChars;

    /// <summary>
    /// Returns a copy so a running task is not affected by later configuration changes.
    /// </summary>
    public SubagentDefinition Clone() => new()
    {
        Name = Name,
        Description = Description,
        Instructions = Instructions,
        Model = Model,
        AllowedTools = AllowedTools?.ToList(),
        MaxTurns = MaxTurns,
        TimeoutSeconds = TimeoutSeconds,
        MaxResultChars = MaxResultChars,
    };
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
    bool Truncated)
{
    /// <summary>True when the run stopped because it hit the configured turn limit.</summary>
    public bool LimitReached { get; init; }
}
