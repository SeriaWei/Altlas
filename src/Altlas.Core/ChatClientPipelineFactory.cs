using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// The decorators wrapped around a provider-facing <see cref="IChatClient"/>, plus the handles
/// the engine needs to drive them (turn budget, per-run resets, calibration).
/// </summary>
/// <param name="Summarizer">The client used for compaction summaries.</param>
/// <param name="Chat">The outermost client the agent loop should call.</param>
/// <param name="TurnTracker">Counts and caps model requests per run.</param>
/// <param name="Calibration">Pairs the sent message list with the provider's reported usage.</param>
/// <param name="RequestCompaction">Compacts oversized in-flight requests before each call.</param>
public sealed record ChatClientPipeline(
    IChatClient Summarizer,
    IChatClient Chat,
    TurnTrackingChatClient TurnTracker,
    CalibrationChatClient Calibration,
    RequestCompactionChatClient RequestCompaction);

/// <summary>
/// Builds the fixed chat-client pipeline once, in one place, instead of wiring the decorator
/// stack by hand inside the engine. The order is deliberate and documented on each layer
/// below; keeping it here makes the stack easy to read, reorder and test.
/// </summary>
public static class ChatClientPipelineFactory
{
    /// <summary>
    /// Wraps <paramref name="chatClient"/> with the layers the agent loop depends on.
    /// </summary>
    /// <param name="chatClient">The provider-facing client built by <see cref="ChatClientFactory"/>.</param>
    /// <param name="session">Supplies token counts and the compaction state.</param>
    /// <param name="summarizer">
    /// Client used for compaction summaries; may differ from <paramref name="chatClient"/>.
    /// Falls back to the provider client when null.
    /// </param>
    /// <param name="onThinking">Receives reasoning deltas; when null the reasoning layer is skipped.</param>
    /// <param name="extraReasoningFields">Provider-specific fields forwarded on reasoning output.</param>
    public static ChatClientPipeline Create(
        IChatClient chatClient,
        SessionManager session,
        IChatClient? summarizer = null,
        Action<string>? onThinking = null,
        IEnumerable<string>? extraReasoningFields = null)
    {
        ArgumentNullException.ThrowIfNull(chatClient);
        ArgumentNullException.ThrowIfNull(session);

        var summarizerClient = summarizer ?? chatClient;

        // Some endpoints answer with the model's raw tool-call markup in the content field
        // instead of a structured tool_calls block. Recover those calls below the agent so the
        // function-invoking loop still runs them.
        var textToolCalls = new TextToolCallChatClient(chatClient);

        // Calibration sits directly above the provider-facing text-tool layer, so it measures
        // the exact message list that is sent and pairs it with the provider's reported usage.
        var calibration = new CalibrationChatClient(textToolCalls, session);

        // Deterministic hard guard: keeps every individual request inside the window even
        // when summarization fails or a single tool result is oversized.
        var sizeGuard = new ToolResultElisionChatClient(calibration, session);

        // Request-time compaction: a single turn can contain an unbounded tool-calling loop
        // whose in-flight messages never reach the session's between-turn compaction check.
        var requestCompaction = new RequestCompactionChatClient(sizeGuard, session, summarizerClient);

        var turnTracker = new TurnTrackingChatClient(requestCompaction);

        // Outermost: reveal reasoning deltas to the UI without disturbing the request.
        IChatClient chat = onThinking is null
            ? turnTracker
            : new ThinkingRevealChatClient(turnTracker, onThinking, extraReasoningFields);

        return new ChatClientPipeline(summarizerClient, chat, turnTracker, calibration, requestCompaction);
    }
}
