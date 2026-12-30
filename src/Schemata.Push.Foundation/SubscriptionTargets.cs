using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Common.Errors;
using Schemata.Entity.Repository;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;

namespace Schemata.Push.Foundation;

/// <summary>
///     Selects managed audiences and resolves exact <see cref="PushEndpoint" /> binding versions
///     within the current repository scope.
/// </summary>
public interface ISubscriptionTargets
{
    /// <summary>Expands a built-in logical audience within the current repository scope.</summary>
    ValueTask<IReadOnlyList<PushEndpoint>> ResolveAsync(PushTarget target, string provider, CancellationToken ct = default);

    /// <summary>Resolves authorized exact versions together, in the order requested.</summary>
    ValueTask<ImmutableArray<PushEndpoint>> ResolveAsync(FixedTarget target, ImmutableArray<string> providers, CancellationToken ct = default);

    /// <summary>
    ///     Finds the active subscription row matching <paramref name="endpoint" /> by exact provider,
    ///     canonical name, and binding version. Never falls back to an older or newer version.
    /// </summary>
    ValueTask<SchemataPushSubscription?> FindAsync(PushEndpoint endpoint, CancellationToken ct = default);

    /// <summary>Reads the exact binding only while it remains in the original audience.</summary>
    async ValueTask<SchemataPushSubscription?> FindAsync(PushEndpoint endpoint, PushTarget? audience, CancellationToken ct) {
        var row = await FindAsync(endpoint, ct);
        return row is not null && IsInAudience(row, audience) ? row : null;
    }

    /// <summary>Retires the exact binding observed by the sender, conditional on its revision.</summary>
    ValueTask<bool> RetireAsync(PushEndpoint endpoint, Guid timestamp, CancellationToken ct = default);

    /// <summary>Checks that the exact binding still belongs to the original audience.</summary>
    ValueTask<TransportStatus?> CheckAsync(PushEndpoint endpoint, PushTarget? target, CancellationToken ct = default);

    internal static bool IsInAudience(SchemataPushSubscription row, PushTarget? target) => target switch {
        RecipientTarget recipient => string.Equals(row.Owner, recipient.Subject, StringComparison.Ordinal),
        ChannelTarget channel     => Array.IndexOf(row.Channels, channel.Channel) >= 0,
        TopicTarget topic         => Array.IndexOf(row.Topics, topic.Topic) >= 0,
        _                         => true,
    };
}

/// <summary>Closed repository adapter implementing <see cref="ISubscriptionTargets" />.</summary>
/// <typeparam name="TPushSubscription">The persisted subscription entity type.</typeparam>
public sealed class SubscriptionTargets<TPushSubscription>(
    IRepository<TPushSubscription> repository, IResourceMutation<TPushSubscription> mutation
) : ISubscriptionTargets
    where TPushSubscription : SchemataPushSubscription
{
    private const int BatchSize = 128;

    #region ISubscriptionTargets Members

    public async ValueTask<IReadOnlyList<PushEndpoint>> ResolveAsync(
        PushTarget target, string provider, CancellationToken ct = default
    ) {
        var membership = target switch {
            ChannelTarget channel => PrepareMembership(row => row.Channels, channel.Channel),
            TopicTarget topic      => PrepareMembership(row => row.Topics, topic.Topic),
            _                      => null,
        };
        var endpoints = new List<PushEndpoint>();
        Guid? last = null;
        int count;
        do {
            count = 0;
            await foreach (var row in repository.ListAsync(q => {
                var query = q.Where(x => x.Provider == provider && x.DeleteTime == null
                                      && x.CanonicalName != null && x.BindingVersion != Guid.Empty);
                if (target is RecipientTarget recipient) query = query.Where(x => x.Owner == recipient.Subject);
                if (membership is not null) query = query.Where(membership);
                if (last is { } cursor) query = query.Where(x => x.Uid.CompareTo(cursor) > 0);
                return query.OrderBy(x => x.Uid).Take(BatchSize)
                    .Select(x => new { x.Uid, x.CanonicalName, x.BindingVersion, x.Provider, x.Owner });
            }, ct, new QueryOptions(IgnoreCache: true))) {
                last = row.Uid;
                count++;
                if (row.CanonicalName is { Length: > 0 } name && string.Equals(row.Provider, provider, StringComparison.Ordinal)
                 && (target is not RecipientTarget recipient || string.Equals(row.Owner, recipient.Subject, StringComparison.Ordinal))) {
                    endpoints.Add(new(provider, name, row.BindingVersion));
                }
            }
        } while (count == BatchSize);

        return endpoints;
    }

    private Expression<Func<TPushSubscription, bool>> PrepareMembership(
        Expression<Func<TPushSubscription, object?>> field, string value
    ) => (repository as IExpressionPredicateProvider<TPushSubscription>)?.PrepareCollectionMember(field, value)
        ?? throw new NotSupportedException("The push subscription repository cannot filter exact collection membership.");

    public async ValueTask<ImmutableArray<PushEndpoint>> ResolveAsync(
        FixedTarget target, ImmutableArray<string> providers, CancellationToken ct = default
    ) {
        var providerNames = providers.ToArray();
        var endpoints = ImmutableArray.CreateBuilder<PushEndpoint>(target.Endpoints.Length);
        foreach (var slice in target.Endpoints.Chunk(BatchSize)) {
            var matches = new Dictionary<SubscriptionRef, string>();
            var names = new string[slice.Length];
            var versions = new Guid[slice.Length];
            for (var i = 0; i < slice.Length; i++) {
                names[i] = slice[i].Subscription;
                versions[i] = slice[i].BindingVersion;
            }

            await foreach (var row in repository.ListAsync(
                               q => q.Where(x => x.CanonicalName != null && names.Contains(x.CanonicalName)
                                              && x.Provider != null && providerNames.Contains(x.Provider)
                                              && versions.Contains(x.BindingVersion) && x.DeleteTime == null)
                                     .Select(x => new { x.CanonicalName, x.Provider, x.BindingVersion }),
                               ct, new QueryOptions(IgnoreCache: true))) {
                if (row.CanonicalName is { } name && row.Provider is { } provider
                 && Array.IndexOf(providerNames, provider) >= 0) {
                    matches.Add(new(name, row.BindingVersion), provider);
                }
            }

            foreach (var endpoint in slice) {
                if (matches.TryGetValue(endpoint, out var provider)) {
                    endpoints.Add(new(provider, endpoint.Subscription, endpoint.BindingVersion));
                }
            }
        }

        return endpoints.ToImmutable();
    }

    public async ValueTask<SchemataPushSubscription?> FindAsync(
        PushEndpoint      endpoint,
        CancellationToken ct = default
    ) {
        ArgumentNullException.ThrowIfNull(endpoint);

        if (endpoint.Version == Guid.Empty
         || string.IsNullOrWhiteSpace(endpoint.Provider)
         || string.IsNullOrWhiteSpace(endpoint.Reference)) {
            return null;
        }

        var row = await repository.SingleOrDefaultAsync(q => {
            var query = q.Where(x => x.Provider == endpoint.Provider
                                  && x.CanonicalName == endpoint.Reference
                                  && x.BindingVersion == endpoint.Version
                                  && x.DeleteTime == null);
            // A tracked entity can retain the credentials and version from an earlier lookup.
            return repository is RepositoryBase<TPushSubscription> source ? source.AsDetachedQuery(query) : query;
        }, ct, new QueryOptions(IgnoreCache: true));
        return row is not null
            && string.Equals(row.Provider, endpoint.Provider, StringComparison.Ordinal)
            && string.Equals(row.CanonicalName, endpoint.Reference, StringComparison.Ordinal) ? row : null;
    }

    public async ValueTask<bool> RetireAsync(PushEndpoint endpoint, Guid timestamp, CancellationToken ct = default) {
        var row = await FindAsync(endpoint, ct);
        if (row is not TPushSubscription subscription || row.Timestamp != timestamp) return false;
        try {
            return await mutation.DeleteAsync(subscription, null, ct: ct) == MutationResult.Applied;
        } catch (AbortedException error) when (SchemataResourceErrors.IsConditionalWriteConflict(error)) {
            return false;
        }
    }

    internal async ValueTask<bool> WriteStateAsync(SchemataPushSubscription row, string value, CancellationToken ct) {
        if (row is not TPushSubscription subscription) return false;
        subscription.ProtectedState = value;
        try {
            return await mutation.UpdateAsync(subscription, null, ct: ct) == MutationResult.Applied;
        } catch (AbortedException error) when (SchemataResourceErrors.IsConditionalWriteConflict(error)) {
            return false;
        }
    }

    public async ValueTask<TransportStatus?> CheckAsync(PushEndpoint endpoint, PushTarget? target, CancellationToken ct = default) {
        var row = await FindAsync(endpoint, ct);
        if (row is null || !ISubscriptionTargets.IsInAudience(row, target)) return TransportStatus.Revoked;
        return row.Paused ? TransportStatus.Skipped : null;
    }

    #endregion
}
