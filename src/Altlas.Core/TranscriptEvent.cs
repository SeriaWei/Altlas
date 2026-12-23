namespace Altlas.Core;

/// <summary>One row of the display transcript as it appeared while the session was live.</summary>
public enum TranscriptEventKind
{
    User,
    Assistant,
    Thinking,
    ToolCall,
    ToolResult,
    System,
}

/// <summary>
/// A display-level event captured while a turn runs. The session stores these alongside the
/// model history so resuming can replay the conversation exactly as the user watched it
/// (thinking blocks, tool cards, timings, outcomes) instead of flattening everything to text.
/// </summary>
/// <param name="Kind">Which transcript item this is.</param>
/// <param name="Text">Prompt, answer, reasoning, argument summary, or raw tool result.</param>
/// <param name="ToolName">Tool name for call/result events.</param>
/// <param name="Summary">One-line result summary for tool results.</param>
/// <param name="ElapsedMilliseconds">Tool duration, rounded to milliseconds.</param>
/// <param name="Outcome">Tool success/failure.</param>
/// <param name="CallId">Provider call id, when known; used to pair a result with its call.</param>
public sealed record TranscriptEvent(
    TranscriptEventKind Kind,
    string Text,
    string? ToolName = null,
    string? Summary = null,
    long ElapsedMilliseconds = 0,
    ToolOutcome Outcome = ToolOutcome.Success,
    string? CallId = null);
