namespace Altlas.Core.Subagents;

/// <summary>
/// A live event emitted by a running subagent. Front ends (CLI, GUI) subscribe to
/// <see cref="SubagentTask.LiveEvent"/> to observe a subagent while it works:
/// streamed reasoning and answer text, tool traffic, state changes, and queued
/// steering messages. Handlers run on the subagent's worker thread; subscribers
/// are responsible for marshalling to their own thread.
/// </summary>
public abstract record SubagentEvent
{
    /// <summary>When the event was raised (UTC).</summary>
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>The task moved from one state to another.</summary>
    public sealed record StateChanged(SubagentState From, SubagentState To) : SubagentEvent;

    /// <summary>A chunk of the subagent's reasoning stream.</summary>
    public sealed record ThinkingDelta(string Text) : SubagentEvent;

    /// <summary>A chunk of the subagent's answer stream.</summary>
    public sealed record TextDelta(string Text) : SubagentEvent;

    /// <summary>The subagent invoked a tool.</summary>
    public sealed record ToolCallStarted(string ToolName, string ArgumentSummary) : SubagentEvent;

    /// <summary>A tool invocation finished.</summary>
    public sealed record ToolCallCompleted(
        string ToolName,
        string Summary,
        string RawResult,
        TimeSpan Elapsed,
        ToolOutcome Outcome) : SubagentEvent;

    /// <summary>
    /// Short human-readable description of what the subagent is doing right now
    /// (e.g. "running Bash", "responding"). Null when idle between activities.
    /// </summary>
    public sealed record ActivityChanged(string? Description) : SubagentEvent;

    /// <summary>A follow-up instruction was queued for delivery at the next turn boundary.</summary>
    public sealed record SteeringQueued(string Message) : SubagentEvent;
}