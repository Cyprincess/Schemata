using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;

internal sealed class ControllableTime(DateTimeOffset initial) : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = initial;

    public override DateTimeOffset GetUtcNow() {
        lock (_gate) {
            return _now;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan delta) {
        List<(TimerCallback Callback, object? State)> due = [];
        lock (_gate) {
            _now += delta;
            for (var i = _timers.Count - 1; i >= 0; i--) {
                var timer = _timers[i];
                if (timer.DueAt <= _now) {
                    _timers.RemoveAt(i);
                    due.Add((timer.Callback, timer.State));
                }
            }
        }

        foreach (var item in due) {
            item.Callback(item.State);
        }
    }

    private void Schedule(ManualTimer timer, TimeSpan dueTime) {
        var fireNow = false;
        lock (_gate) {
            _timers.Remove(timer);
            if (dueTime == Timeout.InfiniteTimeSpan) {
                return;
            }

            if (dueTime <= TimeSpan.Zero) {
                fireNow = true;
            } else {
                timer.DueAt = _now + dueTime;
                _timers.Add(timer);
            }
        }

        if (fireNow) {
            timer.Callback(timer.State);
        }
    }

    private void Remove(ManualTimer timer) {
        lock (_gate) {
            _timers.Remove(timer);
        }
    }

    private sealed class ManualTimer(ControllableTime owner, TimerCallback callback, object? state) : ITimer
    {
        private bool _disposed;

        public TimerCallback Callback { get; } = callback;
        public object? State { get; } = state;
        public DateTimeOffset DueAt { get; set; }

        public bool Change(TimeSpan dueTime, TimeSpan period) {
            if (_disposed) {
                return false;
            }

            owner.Schedule(this, dueTime);
            return true;
        }

        public void Dispose() {
            _disposed = true;
            owner.Remove(this);
        }

        public ValueTask DisposeAsync() {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
