using System.Diagnostics;
using System.Globalization;

namespace Altlas.Core.Subagents;

/// <summary>
/// Runs a <see cref="SubagentDefinition"/> to completion: builds a fresh session and
/// agent engine with an isolated context, executes the task through the normal agent
/// loop, and returns only the final result. The main conversation never sees the
/// subagent's intermediate messages — only the truncated final text.
/// </summary>
public sealed class SubagentRunner
{
    /// <summary>Default cap on agent turns per subagent run.</summary>
    public const int DefaultMaxTurns = 25;

    /// <summary>Default cap on wall-clock seconds per subagent run.</summary>
    public const int DefaultTimeoutSeconds = 600;

    /// <summary>Default cap on characters returned to the main agent.</summary>
    public const int DefaultMaxResultChars = 16_000;

    private readonly Func<SubagentDefinition, string, CancellationToken, Task<SubagentRunOutcome>> _executor;

    /// <summary>
    /// Creates a runner with a custom executor (used by tests to inject a mock engine).
    /// </summary>
    public SubagentRunner(Func<SubagentDefinition, string, CancellationToken, Task<SubagentRunOutcome>> executor)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    }

    /// <summary>
    /// Runs the subagent on the given task and returns its final result.
    /// </summary>
    /// <param name="definition">The subagent definition describing behavior, model, and tools.</param>
    /// <param name="task">The task description the subagent should complete.</param>
    /// <param name="ct">Cancellation token; propagates to the subagent's agent loop.</param>
    public async Task<SubagentResult> RunAsync(
        SubagentDefinition definition,
        string task,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(task);

        var outcome = await _executor(definition, task, ct);

        var maxChars = definition.MaxResultChars > 0
            ? definition.MaxResultChars
            : DefaultMaxResultChars;

        var text = outcome.Text ?? string.Empty;
        if (outcome.LimitReached)
            text += "\n\n[Stopped: reached the maximum number of agent turns]";

        var (result, truncated) = TruncateAtTextElement(text, maxChars);

        return new SubagentResult(
            definition.Name,
            result,
            outcome.Turns,
            outcome.ToolCalls,
            outcome.Elapsed,
            outcome.Cancelled,
            truncated)
        {
            LimitReached = outcome.LimitReached,
        };
    }

    /// <summary>
    /// Truncates text without splitting a UTF-16 surrogate pair or a grapheme cluster.
    /// </summary>
    internal static (string Text, bool Truncated) TruncateAtTextElement(string text, int maxChars)
    {
        if (maxChars <= 0 || text.Length <= maxChars)
            return (text, false);

        var starts = StringInfo.ParseCombiningCharacters(text);
        var keep = 0;
        while (keep < starts.Length && starts[keep] < maxChars)
            keep++;

        var cut = keep < starts.Length ? starts[keep] : text.Length;
        var kept = text[..cut];
        return (kept + $"\n\n[Truncated: subagent result exceeded {maxChars:N0} characters]", true);
    }
}

/// <summary>
/// Raw outcome of a subagent execution before result truncation is applied.
/// </summary>
/// <param name="Text">Final assistant text.</param>
/// <param name="Turns">Agent turns executed.</param>
/// <param name="ToolCalls">Tool invocations performed.</param>
/// <param name="Elapsed">Wall-clock duration.</param>
/// <param name="Cancelled">True when interrupted.</param>
public sealed record SubagentRunOutcome(
    string Text,
    int Turns,
    int ToolCalls,
    TimeSpan Elapsed,
    bool Cancelled)
{
    /// <summary>True when the run stopped at the configured turn limit.</summary>
    public bool LimitReached { get; init; }
}
