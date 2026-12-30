using System;

namespace Schemata.Push.StandardWebhooks.Integration.Tests;

internal sealed class FixedWebhookTime(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan delta) => _now += delta;
}
