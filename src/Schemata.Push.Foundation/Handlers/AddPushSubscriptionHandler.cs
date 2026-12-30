using System;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Dispatch;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;
using Schemata.Abstractions.Advisors;

namespace Schemata.Push.Foundation.Handlers;

/// <summary>
///     Adds a push subscription, returning the existing row for an identical address. A serializable
///     transaction guards the address triple, including retained rows: an exact soft-deleted triple
///     is restored and refreshed in the same transaction instead of inserting.
/// </summary>
/// <typeparam name="TPushSubscription">The persisted subscription entity type.</typeparam>
public sealed class AddPushSubscriptionHandler<TPushSubscription>(
    IServiceProvider                   services,
    IResourceMutation<TPushSubscription> mutation)
    : IRequestHandler<AddPushSubscriptionRequest, SchemataPushSubscription?>
    where TPushSubscription : SchemataPushSubscription, new()
{
    public Task<SchemataPushSubscription?> HandleAsync(
        AddPushSubscriptionRequest request,
        AdviceContext              context,
        CancellationToken          ct = default
    ) {
        var scope = context.ServiceProvider.GetRequiredService<PushSubscriptionScope<TPushSubscription>>();
        return scope.ForOwnerAsync(request.Owner, () => AddAsync(request, scope, ct));
    }

    private async Task<SchemataPushSubscription?> AddAsync(
        AddPushSubscriptionRequest request, PushSubscriptionScope<TPushSubscription> scope, CancellationToken ct
    ) {
        var rules = services.GetRequiredService<PushRegistration>();
        var registration = rules.Normalize(request.Provider, request.ProviderKey, request.Registration, request.Metadata);
        if (registration is not null) {
            await rules.AuthorizeMembershipAsync(request.Principal, request.Owner, request.Provider,
                registration.Channels ?? [], registration.Topics ?? [], ct);
        }
        await using var subscriptions = services.GetRequiredService<IRepository<TPushSubscription>>();
        await using var transaction = subscriptions.Begin(IsolationLevel.Serializable);
        var existing = await subscriptions.SingleOrDefaultAsync(
            query => query.Where(subscription => subscription.Owner == request.Owner
                                              && subscription.Provider == request.Provider
                                              && subscription.ProviderKey == request.ProviderKey),
            ct,
            new QueryOptions(IgnoreSoftDelete: true, IgnoreCache: true));

        if (existing is not null) {
            if (!StringComparer.Ordinal.Equals(existing.Owner, request.Owner)
             || !StringComparer.Ordinal.Equals(existing.Provider, request.Provider)
             || !StringComparer.Ordinal.Equals(existing.ProviderKey, request.ProviderKey)) {
                throw new AlreadyExistsException();
            }

            if (existing.DeleteTime is null) {
                if (registration is not null && !Matches(existing, request, registration)) throw new AlreadyExistsException();
                await transaction.CommitAsync(ct);
                return existing;
            }

            existing.DeleteTime = null;
            existing.PurgeTime  = null;
            existing.Paused     = false;
            existing.Metadata   = request.Metadata;
            existing.Channels   = registration?.Channels ?? [];
            existing.Topics     = registration?.Topics ?? [];
            var undelete = registration is null
                ? await mutation.UpdateAsync(existing, transaction, Operations.Undelete, ct)
                : await scope.EnrollAsync(existing, registration.Binding,
                    () => mutation.UpdateAsync(existing, transaction, Operations.Undelete, ct));
            if (undelete != MutationResult.Applied) {
                return null;
            }
            await transaction.CommitAsync(ct);
            return existing;
        }

        var subscription = new TPushSubscription {
            Owner       = request.Owner,
            Provider    = request.Provider,
            ProviderKey = request.ProviderKey,
            Metadata    = request.Metadata,
            Channels    = registration?.Channels ?? [],
            Topics      = registration?.Topics ?? [],
        };
        var outcome = registration is null
            ? await mutation.CreateAsync(subscription, transaction, ct)
            : await scope.EnrollAsync(subscription, registration.Binding,
                () => mutation.CreateAsync(subscription, transaction, ct));
        if (outcome != MutationResult.Applied) {
            return null;
        }
        await transaction.CommitAsync(ct);
        return subscription;
    }

    private bool Matches(TPushSubscription row, AddPushSubscriptionRequest request, PushSubscriptionRegistration registration) {
        var binding = services.GetRequiredService<PushBindingProtection>().ReadBinding(row);
        return binding is not null && StringComparer.Ordinal.Equals(binding.Address, registration.Binding.Address)
            && PushRegistration.SameMetadata(binding.Credentials, registration.Binding.Credentials)
            && PushRegistration.SameMetadata(row.Metadata, request.Metadata)
            && PushRegistration.SameMembers(row.Channels, registration.Channels)
            && PushRegistration.SameMembers(row.Topics, registration.Topics);
    }
}
