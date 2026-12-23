using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Altlas.Core.Subagents;

/// <summary>
/// Runs a subagent task to completion: hands the task to an executor that builds a fresh
/// session and agent engine with an isolated context, runs the agent loop with steering
/// (queued follow-up messages are delivered at turn boundaries), and returns only the
/// final result. The main conversation never sees the subagent's intermediate messages —
/// only the truncated final text.
/// </summary>
public sealed class SubagentRunner
{
    /// <summary>Default cap on agent turns per subagent run.</summary>
    public const int DefaultMaxTurns = 100;

    /// <summary>Default cap on wall-clock seconds per subagent run.</summary>
    public const int DefaultTimeoutSeconds = 600;

    /// <summary>Default cap on characters returned to the main agent.</summary>
    public const int DefaultMaxResultChars = 16_000;

    private readonly Func<SubagentTask, CancellationToken, Task<SubagentRunOutcome>> _executor;

    /// <summary>
    /// Creates a runner with a custom executor (used by tests to inject a mock engine,
    /// and by the host to build the real one). The executor owns the subagent's engine
    /// and session and is responsible for the steering loop — typically by calling
    /// <see cref="RunWithSteeringAsync"/>.
    /// </summary>
    public SubagentRunner(Func<SubagentTask, CancellationToken, Task<SubagentRunOutcome>> executor)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    }

    /// <summary>
    /// Runs the subagent task and returns its final result.
    /// </summary>
    /// <param name="task">The tracked task to execute.</param>
    /// <param name="ct">Cancellation token; propagates to the subagent's agent loop.</param>
    public async Task<SubagentResult> RunAsync(SubagentTask task, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(task);

        var outcome = await _executor(task, ct);

        var maxChars = task.Definition.MaxResultChars > 0
            ? task.Definition.MaxResultChars
            : DefaultMaxResultChars;

        var text = outcome.Text ?? string.Empty;
        if (outcome.LimitReached)
            text += "\n\n[Stopped: reached the maximum number of agent turns]";

        var (result, truncated) = TruncateAtTextElement(text, maxChars);

        return new SubagentResult(
            task.Definition.Name,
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
    /// Executes the task's agent turns with steering: runs the initial task, then — after
    /// every turn — delivers any queued follow-up messages as a new turn, until the inbox
    /// is empty, the turn budget is exhausted, or cancellation is requested. Turn and tool
    /// counts accumulate across steering turns so the reported stats cover the whole run.
    /// </summary>
    /// <param name="task">The task being run (its definition supplies the turn budget).</param>
    /// <param name="runTurn">
    /// Runs one agent turn on the persistent engine/session for the given message.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    public static Task<SubagentRunOutcome> RunWithSteeringAsync(
        SubagentTask task,
        Func<string, CancellationToken, Task<SubagentRunOutcome>> runTurn,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runTurn);
        return RunWithSteeringAsync(task, (message, _, turnCt) => runTurn(message, turnCt), ct);
    }

    /// <summary>
    /// Same as <see cref="RunWithSteeringAsync(SubagentTask, Func{string, CancellationToken, Task{SubagentRunOutcome}}, CancellationToken)"/>,
    /// but also passes the number of turns still allowed for the whole run. The executor
    /// must apply that limit to its own engine (so a steering turn cannot grant a fresh
    /// <c>MaxTurns</c> allowance); <see cref="int.MaxValue"/> means unlimited.
    /// </summary>
    public static async Task<SubagentRunOutcome> RunWithSteeringAsync(
        SubagentTask task,
        Func<string, int, CancellationToken, Task<SubagentRunOutcome>> runTurn,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(runTurn);

        var budget = task.Definition.MaxTurns > 0 ? task.Definition.MaxTurns : int.MaxValue;
        var stopwatch = Stopwatch.StartNew();

        var outcome = await runTurn(task.TaskDescription, budget, ct);
        var turns = outcome.Turns;
        var toolCalls = outcome.ToolCalls;
        var limitReached = outcome.LimitReached;
        var cancelled = outcome.Cancelled;
        task.SetTurnsUsed(turns);

        while (true)
        {
            var messages = task.DrainSteering();
            if (messages.Count == 0)
            {
                // Close the inbox atomically with the final drain. A message that raced in
                // between the two calls is returned here and still delivered; anything
                // accepted later is rejected instead of being lost silently.
                messages = task.SealSteering();
                if (messages.Count == 0)
                    break;
            }

            if (ct.IsCancellationRequested)
            {
                task.AppendTranscript(new TranscriptEvent(
                    TranscriptEventKind.System,
                    $"Run cancelled; {messages.Count} follow-up message(s) were not delivered."));
                break;
            }

            // A limit stop means this run has already spent the whole turn budget. The
            // engine reports the successful calls only (the rejected request is not a
            // turn), so do not let the remaining-budget math hand out another turn.
            if (limitReached)
            {
                task.AppendTranscript(new TranscriptEvent(
                    TranscriptEventKind.System,
                    $"Turn budget exhausted; {messages.Count} follow-up message(s) were not delivered."));
                break;
            }

            var remaining = budget == int.MaxValue ? int.MaxValue : budget - turns;
            if (remaining <= 0)
            {
                task.AppendTranscript(new TranscriptEvent(
                    TranscriptEventKind.System,
                    $"Turn budget exhausted; {messages.Count} follow-up message(s) were not delivered."));
                break;
            }

            task.EmitActivity("incorporating follow-up instructions");
            outcome = await runTurn(FormatSteeringInjection(messages), remaining, ct);
            turns += outcome.Turns;
            toolCalls += outcome.ToolCalls;
            limitReached |= outcome.LimitReached;
            cancelled |= outcome.Cancelled;
            task.SetTurnsUsed(turns);
        }

        // Cover the cancellation/budget exits above: seal once more and report anything
        // that arrived after the last drain so it is never lost without a trace.
        var late = task.SealSteering();
        if (late.Count > 0)
            task.AppendTranscript(new TranscriptEvent(
                TranscriptEventKind.System,
                $"{late.Count} follow-up message(s) arrived after the run ended and were not delivered."));

        stopwatch.Stop();

        return new SubagentRunOutcome(outcome.Text, turns, toolCalls, stopwatch.Elapsed, cancelled)
        {
            LimitReached = limitReached,
        };
    }

    /// <summary>
    /// Wraps queued follow-up messages into a user message the subagent understands as
    /// new instructions arriving mid-task.
    /// </summary>
    private static string FormatSteeringInjection(IReadOnlyList<string> messages)
    {
        var sb = new StringBuilder();
        sb.Append("[Follow-up instruction received while you were working. ")
          .Append("Incorporate it into your current task and continue.]");

        foreach (var message in messages)
            sb.Append('\n').Append(message);

        return sb.ToString();
    }

    /// <summary>
    /// Truncates text without splitting a UTF-16 surrogate pair or a grapheme cluster and
    /// keeps the requested character budget, including the truncation notice.
    /// </summary>
    internal static (string Text, bool Truncated) TruncateAtTextElement(string text, int maxChars)
    {
        if (maxChars <= 0 || text.Length <= maxChars)
            return (text, false);

        var suffix = $"\n\n[Truncated: subagent result exceeded {maxChars:N0} characters]";
        var bodyLimit = maxChars - suffix.Length;

        if (bodyLimit >= 1)
        {
            var body = CutAtTextElement(text, bodyLimit);
            return (body + suffix, true);
        }

        // Too small to fit the notice: cut to the requested length without splitting
        // an element, so the result still respects MaxResultChars.
        return (CutAtTextElement(text, maxChars), true);
    }

    /// <summary>
    /// Returns the longest prefix of <paramref name="text"/> that ends on a text-element
    /// boundary and is no longer than <paramref name="limit"/> UTF-16 code units.
    /// </summary>
    private static string CutAtTextElement(string text, int limit)
    {
        if (limit <= 0)
            return string.Empty;
        if (limit >= text.Length)
            return text;

        var starts = StringInfo.ParseCombiningCharacters(text);
        var cut = 0;
        for (var i = 0; i < starts.Length; i++)
        {
            var end = i + 1 < starts.Length ? starts[i + 1] : text.Length;
            if (end > limit)
                break;

            cut = end;
        }

        return text[..cut];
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