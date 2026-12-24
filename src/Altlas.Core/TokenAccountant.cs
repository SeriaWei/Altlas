using Microsoft.Extensions.AI;
using Altlas.Core.TokenCounting;

namespace Altlas.Core;

/// <summary>
/// Counts the tokens a session sends: the fixed per-request overhead, the summary + retained
/// history, and (while a turn runs) the live request that is actually in flight. The history
/// count is cached because the tokenizer is expensive and the status bar reads it often.
/// </summary>
/// <remarks>
/// The request view is supplied as a callback rather than passed each time so the cache can
/// be invalidated explicitly when the session history or summary changes, and recomputed from
/// the current state when it is next needed.
/// </remarks>
internal sealed class TokenAccountant
{
    private readonly ITokenCounter _tokens;
    private readonly Func<IReadOnlyList<ChatMessage>> _requestView;

    private int _fixedOverheadTokens;
    private int _liveRequestTokens = -1;
    private int? _cachedHistoryTokens;
    private double _cachedCalibration = 1.0;

    public TokenAccountant(ITokenCounter tokens, Func<IReadOnlyList<ChatMessage>> requestView)
    {
        _tokens = tokens;
        _requestView = requestView;
    }

    /// <summary>
    /// Token cost of the parts of every request that live outside the session history: the
    /// system instructions and the JSON schemas of every exposed tool.
    /// </summary>
    public int FixedOverheadTokens
    {
        get => _fixedOverheadTokens;
        set => _fixedOverheadTokens = Math.Max(0, value);
    }

    /// <summary>
    /// Estimated tokens currently sent: the live request while a turn runs, otherwise the
    /// fixed overhead plus the retained history.
    /// </summary>
    public int EstimatedTokens
    {
        get
        {
            var live = Volatile.Read(ref _liveRequestTokens);
            return live >= 0 ? live : _fixedOverheadTokens + HistoryTokens;
        }
    }

    /// <summary>Records the exact message list being sent, so estimates follow a long tool loop.</summary>
    public void RecordRequest(IReadOnlyList<ChatMessage> request)
        => Volatile.Write(ref _liveRequestTokens, _fixedOverheadTokens + _tokens.CountMessages(request));

    /// <summary>Drops the live-request reading so the stored history is counted again.</summary>
    public void ClearLiveRequest() => Volatile.Write(ref _liveRequestTokens, -1);

    /// <summary>Drops the cached history count; call after anything that changes the request view.</summary>
    public void Invalidate() => _cachedHistoryTokens = null;

    /// <summary>
    /// Token count of the request view (summary + retained history), cached until the
    /// history or the calibration factor changes.
    /// </summary>
    private int HistoryTokens
    {
        get
        {
            var calibration = _tokens.Calibration;
            if (_cachedHistoryTokens is { } cached && calibration == _cachedCalibration)
                return cached;

            var computed = _tokens.CountMessages(_requestView());
            _cachedHistoryTokens = computed;
            _cachedCalibration = calibration;
            return computed;
        }
    }
}
