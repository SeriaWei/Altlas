using Altlas.Core;
using Altlas.Gui.Models;
using Avalonia.Threading;

namespace Altlas.Gui.ViewModels;

/// <summary>
/// Owns the live rate-limit notice: it adds the row, then re-arms a one-shot timer for each
/// whole-second boundary so the remaining wait visibly ticks down instead of sitting frozen.
/// A new retry supersedes the previous countdown, settling the old notice on its full-delay
/// wording. All methods run on the UI thread.
/// </summary>
public sealed class RetryNoticeController
{
    private readonly ChatItemCollection _items;
    private DispatcherTimer? _timer;
    private SystemMessageItem? _item;
    private RetryInfo? _info;

    public RetryNoticeController(ChatItemCollection items) => _items = items;

    /// <summary>Shows a retry notice with a live countdown, replacing any running one.</summary>
    public void Show(RetryInfo info)
    {
        Finish();

        var item = new SystemMessageItem(info.ToNotice(), SystemNoticeKind.Warning);
        _items.Add(item);

        var now = DateTimeOffset.UtcNow;
        var deadline = now + info.Delay;
        var timer = new DispatcherTimer();

        _timer = timer;
        _item = item;
        _info = info;

        timer.Tick += (_, _) =>
        {
            if (!ReferenceEquals(_timer, timer))
            {
                timer.Stop();
                return;
            }

            var at = DateTimeOffset.UtcNow;
            if (RetryCountdown.Remaining(deadline, at) <= TimeSpan.Zero)
            {
                Finish();
                return;
            }

            item.Text = RetryCountdown.Text(info, deadline, at);
            ScheduleNext(at);
        };

        ScheduleNext(now);
        timer.Start();

        void ScheduleNext(DateTimeOffset at)
        {
            var delay = RetryCountdown.DelayUntilNextTick(deadline, at);
            if (delay <= TimeSpan.Zero)
            {
                Finish();
                return;
            }

            // A few milliseconds past the boundary so the tick lands on the new whole
            // second instead of firing just before it and seeing the same reading.
            timer.Interval = delay + TimeSpan.FromMilliseconds(20);
        }
    }

    /// <summary>
    /// Stops the countdown and settles the notice on its full-delay wording. Runs when the
    /// wait ends, when a newer retry supersedes it, and on dispose.
    /// </summary>
    public void Finish()
    {
        _timer?.Stop();
        _timer = null;

        if (_item is { } item && _info is { } info)
            item.Text = info.ToNotice();

        _item = null;
        _info = null;
    }
}
