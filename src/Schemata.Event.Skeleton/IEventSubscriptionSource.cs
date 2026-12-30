using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Event.Skeleton;

/// <summary>Resolves read-only dynamic subscription projections for an inbound event within a scope.</summary>
public interface IEventSubscriptionSource
{
    /// <summary>Matches dynamic subscriptions eligible for <paramref name="scope" />, <paramref name="eventType" />, and <paramref name="correlation" />.</summary>
    ValueTask<IReadOnlyList<EventSubscriptionMatch>> MatchAsync(
        EventConsumptionScope               scope,
        string                              eventType,
        IReadOnlyDictionary<string, string> correlation,
        CancellationToken                   ct = default
    );
}
