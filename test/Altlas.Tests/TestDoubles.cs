using Xunit.Sdk;

namespace Altlas.Tests;

/// <summary>
/// A controllable clock for tests. Timers created through it (including the ones
/// <c>Task.Delay(TimeSpan, TimeProvider, token)</c> registers) fire only when
/// <see cref="Advance"/> moves the clock past their due time, so countdown tests do not
/// wait on wall-clock seconds and cannot skip a tick on a loaded machine.
/// </summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = new();
    private DateTimeOffset _now;

    public ManualTimeProvider(DateTimeOffset? start = null) =>
        _now = start ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
            return _now;
    }

    /// <summary>
    /// Moves the clock forward, firing every timer that comes due along the way in time
    /// order. Callbacks run outside the lock.
    /// </summary>
    public void Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(delta));

        DateTimeOffset target;
        lock (_gate)
            target = _now + delta;

        while (true)
        {
            ManualTimer? due = null;
            lock (_gate)
            {
                foreach (var timer in _timers)
                {
                    if (timer.Due is { } dueAt && dueAt <= target &&
                        (due is null || dueAt < due.Due))
                    {
                        due = timer;
                    }
                }

                if (due is null)
                {
                    _now = target;
                    return;
                }

                if (due.Due > _now)
                    _now = due.Due!.Value;

                due.PrepareFireLocked(_now);
            }

            due.Fire();
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider _owner;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private bool _disposed;

        internal ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state)
        {
            _owner = owner;
            _callback = callback;
            _state = state;
        }

        internal DateTimeOffset? Due;
        internal TimeSpan Period;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_owner._gate)
            {
                if (_disposed)
                    return false;

                _owner._timers.Remove(this);
                Period = period;

                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    Due = null;
                    return true;
                }

                Due = _owner._now + dueTime;
                _owner._timers.Add(this);
                return true;
            }
        }

        public void Dispose()
        {
            lock (_owner._gate)
            {
                _disposed = true;
                Due = null;
                _owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        /// <summary>Re-arms or removes this timer before its callback runs.</summary>
        internal void PrepareFireLocked(DateTimeOffset now)
        {
            if (Period > TimeSpan.Zero && Period != Timeout.InfiniteTimeSpan)
            {
                Due = now + Period;
            }
            else
            {
                Due = null;
                _owner._timers.Remove(this);
            }
        }

        internal void Fire() => _callback(_state);
    }
}

/// <summary>
/// A <see cref="StringWriter"/> that can be read safely while a background renderer task
/// is still writing to it.
/// </summary>
internal sealed class SyncWriter : StringWriter
{
    private readonly object _gate = new();

    public override void Write(char value)
    {
        lock (_gate)
            base.Write(value);
    }

    public override void Write(string? value)
    {
        lock (_gate)
            base.Write(value);
    }

    public override void Write(char[] buffer, int index, int count)
    {
        lock (_gate)
            base.Write(buffer, index, count);
    }

    public override void Write(ReadOnlySpan<char> buffer)
    {
        lock (_gate)
            base.Write(buffer);
    }

    public override string ToString()
    {
        lock (_gate)
            return base.ToString();
    }
}

/// <summary>Polls a writer until an expected substring appears, or fails with the output so far.</summary>
internal static class WaitFor
{
    public static string Output(SyncWriter writer, Func<string, bool> condition, string what, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            var text = writer.ToString();
            if (condition(text))
                return text;

            if (Environment.TickCount64 > deadline)
                throw new XunitException($"Timed out waiting for {what}. Output so far:{Environment.NewLine}{text}");

            Thread.Sleep(5);
        }
    }
}
