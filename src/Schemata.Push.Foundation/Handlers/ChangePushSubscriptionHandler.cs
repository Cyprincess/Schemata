using System;
using System.Linq;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Common;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.Foundation.Handlers;

internal sealed record ChangePushSubscriptionRequest(string Owner, string Reference, Guid BindingVersion, Guid Timestamp,
                                                      PushBindingChange Change) : ICommand<PushSubscriptionInfo>, IRequestPrincipal
{
    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }
}

internal sealed record PushBindingChange(PushBindingMaterial? Binding = null, string? State = null,
                                         ManagedEnrollment? Enrollment = null, bool? Paused = null)
{
    public override string ToString() => nameof(PushBindingChange);
}

internal sealed class ChangePushSubscriptionHandler<TSubscription>(IServiceProvider services, IResourceMutation<TSubscription> mutation)
    : IRequestHandler<ChangePushSubscriptionRequest, PushSubscriptionInfo>
    where TSubscription : SchemataPushSubscription
{
    public Task<PushSubscriptionInfo> HandleAsync(ChangePushSubscriptionRequest request, AdviceContext context, CancellationToken ct = default) {
        if (ResourceNameDescriptor.ForType<TSubscription>().ParseCanonicalName(request.Reference) is null) {
            throw PushRegistration.Invalid("subscription");
        }
        if (request.BindingVersion == Guid.Empty) throw PushRegistration.Invalid("binding_version");
        if (request.Timestamp == Guid.Empty) throw PushRegistration.Invalid("timestamp");

        var scope = context.ServiceProvider.GetRequiredService<PushSubscriptionScope<TSubscription>>();
        return scope.ForOwnerAsync(request.Owner, () => ChangeAsync(request, scope, ct));
    }

    private async Task<PushSubscriptionInfo> ChangeAsync(
        ChangePushSubscriptionRequest request, PushSubscriptionScope<TSubscription> scope, CancellationToken ct
    ) {
        var registration = services.GetRequiredService<PushRegistration>();
        var protection   = services.GetRequiredService<PushBindingProtection>();
        await using var repository  = services.GetRequiredService<IRepository<TSubscription>>();
        var row = await repository.SingleOrDefaultAsync(
            query => query.Where(candidate => candidate.Owner == request.Owner && candidate.CanonicalName == request.Reference
                                          && candidate.DeleteTime == null),
            ct, new QueryOptions(IgnoreCache: true));
        if (row is null || !string.Equals(row.Owner, request.Owner, StringComparison.Ordinal)
         || !string.Equals(row.CanonicalName, request.Reference, StringComparison.Ordinal)) throw new NotFoundException();
        if (row.BindingVersion != request.BindingVersion || row.Timestamp != request.Timestamp) throw new AbortedException();

        if (request.Change.Paused is { } paused && row.Paused == paused) return PushSubscriptionInfo.From(row);
        var provider = row.Provider ?? string.Empty;
        var key = row.ProviderKey ?? string.Empty;
        if (request.Principal is { } caller && (request.Change.Enrollment is not null || request.Change.Binding is not null)) {
            var policy = services.GetKeyedService<IPushSubscriptionControlPolicy>(provider) ?? throw new PermissionDeniedException();
            await policy.AuthorizeCreateAsync(caller, request.Owner, key,
                request.Change.Enrollment is { } replacement ? replacement.Metadata : row.Metadata, ct);
        }

        await using var transaction = repository.Begin();
        MutationResult result;
        if (request.Change.Paused is { } requestedPause) {
            row.Paused = requestedPause;
            result = await mutation.UpdateAsync(row, transaction, ct: ct);
        } else if (request.Change.Enrollment is { } enrollment) {
            var received = registration.Normalize(enrollment.Registration, provider, key, enrollment.Metadata);
            await registration.AuthorizeMembershipAsync(request.Principal, request.Owner, provider,
                received.Channels ?? [], received.Topics ?? [], ct);
            row.Metadata = enrollment.Metadata;
            row.Channels = received.Channels ?? [];
            row.Topics   = received.Topics ?? [];
            result = await scope.EnrollAsync(row, received.Binding, () => mutation.UpdateAsync(row, transaction, ct: ct));
        } else {
            var current = protection.ReadBinding(row) ?? throw new FailedPreconditionException();
            if (request.Change.Binding is { } binding) {
                if (!StringComparer.Ordinal.Equals(current.Address, binding.Address)) throw PushRegistration.Invalid("registration.binding.address");
                registration.Validate(provider, key, binding, row.Metadata);
                row.ProtectedBinding = protection.ProtectBinding(row, binding);
                row.ProtectedState   = null;
            } else if (request.Change.State is { } state) {
                registration.ValidateState(state);
                row.ProtectedState = protection.ProtectState(row, state);
            } else {
                row.ProtectedState = null;
            }
            result = await mutation.UpdateAsync(row, transaction, ct: ct);
        }

        if (result != MutationResult.Applied) throw new FailedPreconditionException();
        await transaction.CommitAsync(ct);
        return PushSubscriptionInfo.From(row);
    }
}
