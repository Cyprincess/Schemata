using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Entity.Repository;
using Schemata.Event.Foundation.Entities;
using Schemata.Event.Skeleton;

namespace Schemata.Event.Foundation.Runtime;

/// <summary>
///     Repository-backed <see cref="IEventSubscriptionSource" /> querying
///     <see cref="SchemataEventSubscription" /> rows narrowed by event name, scope kinds, and ordinal
///     business correlation filters.
/// </summary>
public sealed class RepositoryEventSubscriptionSource(IRepository<SchemataEventSubscription> repository)
    : IEventSubscriptionSource
{
    public async ValueTask<IReadOnlyList<EventSubscriptionMatch>> MatchAsync(
        EventConsumptionScope               scope,
        string                              eventType,
        IReadOnlyDictionary<string, string> correlation,
        CancellationToken                   ct = default
    ) {
        ArgumentNullException.ThrowIfNull(scope);
        if (string.IsNullOrWhiteSpace(eventType) || scope.SubscriptionKinds.Count == 0) {
            return Array.Empty<EventSubscriptionMatch>();
        }

        List<EventSubscriptionMatch>? matches = null;
        await foreach (var subscription in repository.ListAsync(q => q.Where(s => s.EventType == eventType), ct)) {
            if (!string.Equals(subscription.EventType, eventType, StringComparison.Ordinal)) {
                continue;
            }

            if (string.IsNullOrWhiteSpace(subscription.Kind) || !scope.SubscriptionKinds.Contains(subscription.Kind)) {
                continue;
            }

            if (!MatchesCorrelation(subscription.CorrelationFilter, correlation)) {
                continue;
            }

            (matches ??= []).Add(new(
                subscription.SubscriptionId,
                subscription.Kind,
                subscription.EventType,
                subscription.Target,
                subscription.Token,
                subscription.Element));
        }

        return matches is null ? Array.Empty<EventSubscriptionMatch>() : matches;
    }

    private static bool MatchesCorrelation(
        Dictionary<string, string>?          filter,
        IReadOnlyDictionary<string, string>? correlation
    ) {
        if (filter is not { Count: > 0 }) {
            return true;
        }

        if (correlation is null) {
            return false;
        }

        foreach (var (key, value) in filter) {
            if (!correlation.TryGetValue(key, out var actual) || !string.Equals(actual, value, StringComparison.Ordinal)) {
                return false;
            }
        }

        return true;
    }
}
