using Microsoft.Extensions.AI;

namespace Altlas.Core.TokenCounting;

/// <summary>
/// Counts the tokens a message list will cost when sent to a model.
/// <para>
/// Neither Microsoft Agent Framework nor Microsoft.Extensions.AI exposes a pre-send
/// token count: the only usage information either library surfaces is
/// <see cref="UsageDetails"/> on the <em>response</em>, i.e. after the request has
/// already been paid for. A budget check therefore has to estimate before sending,
/// and this abstraction is that estimate. Implementations differ in fidelity —
/// <see cref="TiktokenTokenCounter"/> runs the model's real BPE vocabulary,
/// <see cref="HeuristicTokenCounter"/> falls back to a character heuristic.
/// </para>
/// </summary>
public interface ITokenCounter
{
    /// <summary>
    /// Multiplier applied to every count. Starts at 1.0 and is nudged by
    /// <see cref="Calibration"/> once the provider reports real usage.
    /// </summary>
    double Calibration { get; }

    /// <summary>Approximate token count for a plain string.</summary>
    int CountText(string? text);

    /// <summary>Approximate token count for a single message, including framing overhead.</summary>
    int CountMessage(ChatMessage message);

    /// <summary>Approximate token count for a message list, including framing overhead.</summary>
    int CountMessages(IReadOnlyList<ChatMessage> messages);

    /// <summary>
    /// Feeds a provider-reported input token count back into the estimate. The ratio
    /// between what was counted and what the provider actually billed corrects for
    /// tokenizer drift (different encoding, tool-schema framing, hidden system
    /// content). Returns the calibration factor in effect after the update.
    /// </summary>
    /// <param name="estimatedTokens">The estimate that produced the request.</param>
    /// <param name="actualInputTokens">The provider's reported input token count.</param>
    double Observe(int estimatedTokens, int? actualInputTokens);

    /// <summary>
    /// Feeds provider usage back for a request whose messages are known. The raw,
    /// uncalibrated count of those messages is compared against the reported usage, so
    /// the factor measures vocabulary accuracy rather than its own previous value.
    /// </summary>
    /// <param name="sentMessages">The exact messages the provider was sent.</param>
    /// <param name="actualInputTokens">The provider's reported input token count.</param>
    double ObserveUsage(IReadOnlyList<ChatMessage> sentMessages, int? actualInputTokens);

    /// <summary>
    /// Raw (uncalibrated) count for a message list. Callers that compare against
    /// provider usage must use this, not <see cref="CountMessages"/>: the calibrated
    /// count already contains the factor and would feed it back into itself.
    /// </summary>
    int CountRawMessages(IReadOnlyList<ChatMessage> messages);

    /// <summary>Raw (uncalibrated) count for a single message.</summary>
    int CountRawMessage(ChatMessage message);
}
