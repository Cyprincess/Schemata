using System.Collections.Generic;
using Schemata.Push.Skeleton.Models;
using System.Linq;
using Schemata.Push.Skeleton;

namespace Schemata.Push.Http.Models;

public sealed class PushSubscriptionListResponse(PushSubscriptionPage<PushSubscriptionInfo> page) : IPushLinkResult
{
    public IReadOnlyList<PushSubscriptionInfo> Subscriptions { get; } = page.Subscriptions;

    public string? NextPageToken { get; } = page.NextPageToken;

    IEnumerable<string> IPushLinkResult.GetLinkProviders() => Subscriptions.Select(subscription => subscription.Provider ?? string.Empty);
}
