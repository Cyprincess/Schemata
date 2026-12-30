using System;
using System.Collections.Concurrent;
using System.Threading;
using Moq;

namespace Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;

internal sealed class TimerClock(ConcurrentQueue<string> trace) : TimeProvider
{
    internal DateTime Now { get; set; } = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public override DateTimeOffset GetUtcNow() => new(Now);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
        // Long schedule delays stay registered while the test advances the dispatcher's clock.
        if (dueTime < TimeSpan.FromHours(1)) return System.CreateTimer(callback, state, dueTime, period);
        var timer = new Mock<ITimer>();
        trace.Enqueue("refresh");
        timer.Setup(t => t.Dispose()).Callback(() => trace.Enqueue("retire"));
        return timer.Object;
    }
}
