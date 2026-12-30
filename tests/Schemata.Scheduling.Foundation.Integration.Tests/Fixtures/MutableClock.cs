using System;

namespace Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;

public sealed class MutableClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public DateTime Now => _now.UtcDateTime;

    public override DateTimeOffset GetUtcNow() { return _now; }

    public void Advance(TimeSpan delta) { _now += delta; }
}
