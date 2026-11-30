// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

namespace SharpHarness.Scaffold.Tests;

// Deterministic monotonic and UTC time source for deadline and approval tests.
internal sealed class ManualClock : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private TaskCompletionSource _changed = NewSignal();
    private long _ticks;
    private static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() { lock (_gate) return _ticks; }
    public override DateTimeOffset GetUtcNow() { lock (_gate) return Epoch.AddTicks(_ticks); }
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    internal void Advance(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(duration));
        List<ManualTimer> due;
        lock (_gate)
        {
            _ticks = checked(_ticks + duration.Ticks);
            due = _timers.Where(t => t.Due <= _ticks).ToList();
            foreach (var timer in due)
                timer.Due = timer.Period <= 0 ? long.MaxValue : checked(_ticks + timer.Period);
            Signal();
        }
        foreach (var timer in due)
            timer.Invoke();
    }

    internal async Task WaitForTimerAsync(TimeSpan delay, CancellationToken token)
    {
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                if (_timers.Any(t => t.Due != long.MaxValue && t.Due - _ticks == delay.Ticks))
                    return;
                changed = _changed.Task;
            }
            await changed.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private void Signal()
    {
        var old = _changed;
        _changed = NewSignal();
        old.TrySetResult();
    }

    private sealed class ManualTimer(ManualClock owner, TimerCallback callback, object? state) : ITimer
    {
        internal long Due { get; set; } = long.MaxValue;
        internal long Period { get; private set; }
        private bool _disposed;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
            {
                if (_disposed)
                    return false;
                if (!owner._timers.Contains(this))
                    owner._timers.Add(this);
                Due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : checked(owner._ticks + dueTime.Ticks);
                Period = period == Timeout.InfiniteTimeSpan ? -1 : period.Ticks;
                owner.Signal();
                return true;
            }
        }

        internal void Invoke()
        {
            lock (owner._gate)
                if (_disposed)
                    return;
            callback(state);
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                _disposed = true;
                owner._timers.Remove(this);
                owner.Signal();
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
