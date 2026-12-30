using Schemata.Dispatch;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.Foundation.Commands;

public sealed record GetPushSubscriptionsQuery(
    string  Owner,
    string? Provider  = null,
    int     PageSize  = 0,
    string? PageToken = null
) : IQuery<PushSubscriptionPage<SchemataPushSubscription>>;
