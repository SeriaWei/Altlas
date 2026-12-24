using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Altlas.Core.Logging;

namespace Altlas.Core;

/// <summary>
/// Keeps every individual model request inside the context window by compacting the
/// outgoing message list when it crosses the session's compression threshold.
///
/// <para>
/// Session-level compaction runs once before a turn, but a single turn can contain an
/// unbounded function-calling loop. The framework appends each assistant tool call and
/// tool result to its in-flight message list and sends the whole list again on the next
/// round-trip; the session history is only updated when the run completes. Without a
/// guard at this layer a long tool loop therefore overflows the window before the next
/// turn-level check can run.
/// </para>
///
/// <para>
/// This client sits above the deterministic <see cref="ToolResultElisionChatClient"/>
/// and summarises older in-flight messages into a rolling continuation brief, keeping a
/// recent tail verbatim. It never mutates the session history or the framework's
/// in-flight list: the compacted view exists only for the request being sent. The
/// durable session compaction still runs on the next turn, using the full history.
/// </para>
/// </summary>
public sealed class RequestCompactionChatClient : DelegatingChatClient
{
    private const string SummaryPrefix = "[Conversation Summary]\n";

    private readonly SessionManager _session;
    private readonly IChatClient _summarizer;
    private readonly ContextCompactor _compactor;
    private readonly object _gate = new();

    private string? _rollingSummary;
    private int _coveredCount;
    private ChatMessage? _coveredAnchor;
    private bool _initialized;

    /// <param name="innerClient">The next client in the request pipeline.</param>
    /// <param name="session">Session whose window, token counter and history shape apply.</param>
    /// <param name="summarizer">
    /// Client used for the summarization requests. This should be the raw/compaction
    /// client, not this pipeline, so a summary request never recurses into compaction.
    /// </param>
    public RequestCompactionChatClient(
        IChatClient innerClient,
        SessionManager session,
        IChatClient summarizer)
        : base(innerClient)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _summarizer = summarizer ?? throw new ArgumentNullException(nameof(summarizer));
        _compactor = new ContextCompactor(session.TokenCounter, session.MaxContextTokens);
    }

    /// <summary>
    /// Starts a fresh rolling-compaction window for a new agent turn. The framework's
    /// in-flight message list is rebuilt from the session history on every run, so a
    /// summary cached for the previous run cannot be reused.
    /// </summary>
    public void Reset()
    {
        lock (_gate)
        {
            _rollingSummary = null;
            _coveredCount = 0;
            _coveredAnchor = null;
            _initialized = false;
        }
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken ct = default)
    {
        var prepared = await PrepareAsync(messages, ct).ConfigureAwait(false);
        return await base.GetResponseAsync(prepared, options, ct).ConfigureAwait(false);
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var prepared = await PrepareAsync(messages, ct).ConfigureAwait(false);

        await foreach (var update in base
            .GetStreamingResponseAsync(prepared, options, ct)
            .ConfigureAwait(false))
        {
            yield return update;
        }
    }

    /// <summary>
    /// Returns the request view to send. Below the threshold the original list is
    /// returned untouched; above it older messages are folded into a rolling summary
    /// while the recent tail is kept verbatim.
    /// </summary>
    internal async Task<List<ChatMessage>> PrepareAsync(
        IEnumerable<ChatMessage> messages,
        CancellationToken ct = default)
    {
        var list = messages as List<ChatMessage> ?? messages.ToList();

        if (_session.MaxContextTokens <= 0 || _session.CompressionThreshold <= 0)
            return list;

        var threshold = _session.MaxContextTokens * _session.CompressionThreshold;
        if (EstimateTokens(list) < threshold)
            return list;

        var leading = CountLeadingSystem(list);
        string? sessionSummary = null;
        for (var i = 0; i < leading; i++)
        {
            var text = list[i].Text;
            if (text is not null && text.StartsWith(SummaryPrefix, StringComparison.Ordinal))
            {
                sessionSummary = text[SummaryPrefix.Length..];
                break;
            }
        }

        string? rolling;
        int covered;
        lock (_gate)
        {
            var valid = _initialized
                && _coveredCount >= leading
                && _coveredCount <= list.Count
                && (_coveredAnchor is null
                    ? _coveredCount == leading
                    : _coveredCount > 0 && ReferenceEquals(list[_coveredCount - 1], _coveredAnchor));

            if (!valid)
            {
                _initialized = true;
                _rollingSummary = sessionSummary;
                _coveredCount = leading;
                _coveredAnchor = leading > 0 ? list[leading - 1] : null;
            }

            rolling = _rollingSummary;
            covered = _coveredCount;
        }

        var keepBudget = _compactor.CalculateKeepBudget();
        var cut = ContextCompactor.FindSafeCut(list, covered, keepBudget, _session.TokenCounter);

        if (cut > covered)
        {
            var toSummarize = new List<ChatMessage>(cut - covered);
            for (var i = covered; i < cut; i++)
                toSummarize.Add(list[i]);

            try
            {
                var summary = await _compactor
                    .SummarizeAsync(_summarizer, rolling, toSummarize, focus: null, ct)
                    .ConfigureAwait(false);
                summary = _compactor.ValidateSummary(summary);

                lock (_gate)
                {
                    _rollingSummary = summary;
                    _coveredCount = cut;
                    _coveredAnchor = list[cut - 1];
                }

                rolling = summary;
                covered = cut;
                Log.Info("request-compaction",
                    $"Compacted in-flight request prefix ({toSummarize.Count} message(s)); " +
                    $"retaining {list.Count - cut} recent message(s)");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Request compaction is best-effort; the deterministic size guard below
                // still keeps the outgoing request inside the window.
                Log.Warning("request-compaction",
                    $"In-flight compaction failed; sending the uncompacted request for now: {ex.Message}");
            }
        }

        // If nothing was compacted and no summary exists, there is no reason to rebuild.
        if (covered == leading && string.IsNullOrWhiteSpace(rolling) && sessionSummary is null)
            return list;

        var compacted = new List<ChatMessage>(list.Count - covered + leading + 1);

        // Preserve real leading system prompts, but replace the old summary marker with
        // the rolling summary (or drop it when there is none).
        for (var i = 0; i < leading; i++)
        {
            var text = list[i].Text;
            if (text is not null && text.StartsWith(SummaryPrefix, StringComparison.Ordinal))
                continue;
            compacted.Add(list[i]);
        }

        if (!string.IsNullOrWhiteSpace(rolling))
            compacted.Add(new ChatMessage(ChatRole.System, SummaryPrefix + rolling));

        for (var i = covered; i < list.Count; i++)
            compacted.Add(list[i]);

        return compacted;
    }

    private int EstimateTokens(IReadOnlyList<ChatMessage> messages)
        => _session.FixedOverheadTokens + _session.TokenCounter.CountMessages(messages);

    private static int CountLeadingSystem(IReadOnlyList<ChatMessage> messages)
    {
        var count = 0;
        while (count < messages.Count && messages[count].Role == ChatRole.System)
            count++;
        return count;
    }
}
