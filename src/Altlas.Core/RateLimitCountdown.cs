namespace Altlas.Core;

/// <summary>
/// Timing and text for a live HTTP 429 retry countdown, shared by the CLI renderer and the
/// GUI so both show the same reading at the same moment. Every method takes "now" as a
/// parameter, so callers can drive the countdown from a background timer, a UI dispatcher
/// timer or a test clock without duplicating the rounding rules.
/// </summary>
public static class RateLimitCountdown
{
    /// <summary>
    /// Longest a poller should sleep between checks for a changed reading. Used by the CLI
    /// renderer, which only redraws when the whole second changes.
    /// </summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>Remaining wait at <paramref name="now"/>, never negative.</summary>
    public static TimeSpan Remaining(DateTimeOffset deadline, DateTimeOffset now) =>
        deadline > now ? deadline - now : TimeSpan.Zero;

    /// <summary>
    /// The notice to show at <paramref name="now"/>: the ticking reading while time remains,
    /// or the full-delay notice once the wait is over, so a transcript entry settles on a
    /// complete statement of what was waited for instead of freezing on a partial second.
    /// </summary>
    public static string Text(RateLimitRetryInfo info, DateTimeOffset deadline, DateTimeOffset now)
    {
        var remaining = deadline - now;
        return remaining > TimeSpan.Zero ? info.ToNotice(remaining) : info.ToNotice();
    }

    /// <summary>
    /// How long until the displayed whole-second reading can next change. A callback timer
    /// can arm itself for this delay instead of polling: "in 5s" stays 5s until the remaining
    /// time drops to 4 seconds, so there is one wake-up per visible tick. Callers should add
    /// a small guard so the callback lands just after the boundary, not just before it.
    /// </summary>
    public static TimeSpan DelayUntilNextTick(DateTimeOffset deadline, DateTimeOffset now)
    {
        var remaining = deadline - now;
        if (remaining <= TimeSpan.Zero)
            return TimeSpan.Zero;

        var shown = (int)Math.Ceiling(remaining.TotalSeconds);
        // The reading drops from `shown` to `shown - 1` once remaining reaches shown - 1s.
        var delay = remaining - TimeSpan.FromSeconds(shown - 1);
        return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
    }
}
