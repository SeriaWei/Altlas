using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// Calibrates the token estimator against the provider's own usage numbers.
///
/// <para>
/// This client sits directly above the provider-facing layer, below request compaction
/// and deterministic elision, which is the only place where the pairing between "what we
/// estimated" and "what the provider billed" is exact. The session-level estimate cannot
/// be used for this: by the time a response arrives the turn's messages have been
/// appended to the history, so the session total describes a <em>different, larger</em>
/// request than the one that was billed. Fitting a ratio across that mismatch would
/// inflate the calibration factor on every turn.
/// </para>
///
/// <para>
/// The estimate is taken from the messages this client actually receives, i.e. after
/// <see cref="RequestCompactionChatClient"/> and <see cref="ToolResultElisionChatClient"/>
/// rewrote the request. The provider bills that rewritten list, so measuring before it
/// would compare a larger estimate with a smaller bill and drive the factor down.
/// </para>
///
/// <para>
/// Only the <em>first</em> request of a run is observed. Later requests carry the tool
/// traffic the model has produced since, which the local count cannot predict — it never
/// sees the provider's tool-call framing. Feeding those in would corrupt the factor with
/// noise that says nothing about vocabulary accuracy. The first request is the one that
/// carries a complete, locally known payload.
/// </para>
/// </summary>
public sealed class CalibrationChatClient : DelegatingChatClient
{
    private readonly SessionManager _session;
    private bool _observedThisRun;

    public CalibrationChatClient(IChatClient innerClient, SessionManager session)
        : base(innerClient)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    /// <summary>Starts a fresh observation window for a new agent turn.</summary>
    public void Reset() => _observedThisRun = false;

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken ct = default)
    {
        var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        var observe = ShouldObserve();
        _session.RecordRequest(list);

        var response = await base.GetResponseAsync(messages, options, ct).ConfigureAwait(false);

        if (observe)
            Observe(list, response.Usage);

        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        var observe = ShouldObserve();
        // Every request of a tool loop is recorded, not only the observed first one, so the
        // displayed context keeps up with the in-flight messages.
        _session.RecordRequest(list);
        UsageDetails? usage = null;

        await foreach (var update in base
            .GetStreamingResponseAsync(messages, options, ct)
            .ConfigureAwait(false))
        {
            // Streaming responses report usage on a trailing update, not on the update
            // that carries the text, so it has to be collected as it passes by.
            foreach (var content in update.Contents ?? Enumerable.Empty<AIContent>())
            {
                if (content is UsageContent { Details: { } details })
                    usage = details;
            }

            yield return update;
        }

        if (observe)
            Observe(list, usage);
    }

    /// <summary>
    /// Compares the local estimate against the provider's reported input.
    ///
    /// <para>
    /// The baseline must include <see cref="SessionManager.FixedOverheadTokens"/>: the
    /// system instructions and tool schemas are sent on every request, so the provider
    /// bills for them, but they are not in the message list this client sees. Leaving
    /// them out makes the provider look like it charged far more than we counted and
    /// drives the factor to its ceiling — with a 3k-token overhead against a 23-token
    /// history the ratio is ~130x, so calibration would sit at the 2.5 clamp forever and
    /// inflate every subsequent estimate.
    /// </para>
    /// </summary>
    private void Observe(IReadOnlyList<ChatMessage> messages, UsageDetails? usage)
    {
        var input = ToInt(usage?.InputTokenCount);
        if (input is null)
            return;

        _session.TokenCounter.Observe(
            _session.FixedOverheadTokens + _session.TokenCounter.CountRawMessages(messages),
            input);
    }

    /// <summary>
    /// True while this run has not yet been observed, and claims the slot so the check
    /// and the claim cannot be interleaved.
    /// </summary>
    private bool ShouldObserve()
    {
        if (_observedThisRun)
            return false;

        _observedThisRun = true;
        return true;
    }

    /// <summary>
    /// InputTokenCount, never TotalTokenCount: the total includes the model's output and
    /// reasoning tokens, which are not part of what was estimated. Comparing an
    /// input-only estimate against an input+output total would report a permanent
    /// overrun and inflate the factor on every turn.
    /// </summary>
    private static int? ToInt(long? value)
        => value is > 0 and <= int.MaxValue ? (int)value.Value : null;
}
