using Altlas.Core;
using Altlas.Ui;
using Xunit;

namespace Altlas.Tests;

public class RateLimitCountdownTests
{
    private static readonly RateLimitRetryInfo Info =
        new(1, 5, TimeSpan.FromSeconds(5), "quota_exceeded_error: 8");

    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Text_CountsDownInWholeSeconds_ThenSettlesOnTheFullDelay()
    {
        var deadline = Start + TimeSpan.FromSeconds(5);

        Assert.Contains("in 5s", RateLimitCountdown.Text(Info, deadline, Start));
        Assert.Contains("in 5s", RateLimitCountdown.Text(Info, deadline, Start + TimeSpan.FromMilliseconds(100)));
        Assert.Contains("in 4s", RateLimitCountdown.Text(Info, deadline, Start + TimeSpan.FromSeconds(1)));
        Assert.Contains("in 1s", RateLimitCountdown.Text(Info, deadline, deadline - TimeSpan.FromMilliseconds(400)));

        // Once the wait is over the notice settles on its full-delay wording, never "in 0s".
        var done = RateLimitCountdown.Text(Info, deadline, deadline);
        Assert.Contains("in 5s", done);
        Assert.DoesNotContain("0s", done);
    }

    [Fact]
    public void DelayUntilNextTick_LandsOnTheWholeSecondBoundary()
    {
        var deadline = Start + TimeSpan.FromSeconds(5);

        Assert.Equal(TimeSpan.FromSeconds(1), RateLimitCountdown.DelayUntilNextTick(deadline, Start));
        Assert.Equal(TimeSpan.FromMilliseconds(500),
            RateLimitCountdown.DelayUntilNextTick(deadline, Start + TimeSpan.FromMilliseconds(500)));
        Assert.Equal(TimeSpan.FromMilliseconds(100),
            RateLimitCountdown.DelayUntilNextTick(deadline, deadline - TimeSpan.FromMilliseconds(100)));
        Assert.Equal(TimeSpan.Zero, RateLimitCountdown.DelayUntilNextTick(deadline, deadline));
    }

    [Fact]
    public void Truncate_CountsDisplayCellsAndNeverExceedsTheWidth()
    {
        var caps = new ConsoleCapabilities(Ansi: true, Unicode: true, Interactive: true, Width: 80, Height: 24);
        var theme = new Theme(caps);

        Assert.Equal("…", theme.Truncate("abcdef", 1));
        Assert.Equal("ab…", theme.Truncate("abcdef", 3));
        Assert.Equal("abcd", theme.Truncate("abcd", 4));   // fits untouched
        Assert.Equal("中文…", theme.Truncate("中文字", 5)); // wide glyphs take two cells each
        Assert.Equal(3, DisplayWidth.Of(theme.Truncate("中文字", 4)));
        Assert.Equal(string.Empty, theme.Truncate("abcdef", 0));
    }

    [Fact]
    public void Truncate_PlainConsole_UsesAsciiMarkerWithinBudget()
    {
        var theme = new Theme(ConsoleCapabilities.Plain);

        Assert.Equal(">", theme.Truncate("abcdef", 1));
        Assert.Equal("ab>", theme.Truncate("abcdef", 3));
    }
}
