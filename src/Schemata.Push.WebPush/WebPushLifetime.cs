using System;
using Microsoft.Extensions.Options;
using Schemata.Push.Skeleton;

namespace Schemata.Push.WebPush;

internal sealed class WebPushLifetime(IOptions<WebPushOptions> options) : IPushLifetime
{
    public DateTimeOffset? GetExpiry(DateTimeOffset submittedAt, PushOptions deliveryOptions) {
        var ttl = deliveryOptions.TimeToLive ?? options.Value.DefaultTimeToLive;
        if (ttl < TimeSpan.Zero) {
            throw new ArgumentOutOfRangeException(nameof(deliveryOptions), "Web Push TTL must be non-negative.");
        }

        return submittedAt + ttl;
    }
}
