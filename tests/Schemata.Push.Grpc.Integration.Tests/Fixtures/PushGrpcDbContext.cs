using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Commands;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Push.Grpc.Integration.Tests.Fixtures;

public class PushGrpcDbContext(DbContextOptions<PushGrpcDbContext> options) : DbContext(options)
{
    public DbSet<SchemataPushSubscription> Subscriptions { get; set; } = null!;
    public DbSet<SchemataJob>              Jobs          { get; set; } = null!;
    public DbSet<SchemataJobExecution>     Executions    { get; set; } = null!;
}

public sealed class RecordingTransport(string name) : IPushTransport
{
    public ConcurrentQueue<PushAttempt> Deliveries { get; } = new();

    public ValueTask<TransportResult> TrySendAsync(PushAttempt attempt, CancellationToken ct = default) {
        Deliveries.Enqueue(attempt);
        return ValueTask.FromResult(name switch {
            "ok"      => new TransportResult(TransportStatus.Accepted, Receipt: "rcpt-ok"),
            "partner" => new TransportResult(TransportStatus.Accepted, Receipt: "rcpt-partner"),
            "later"   => new TransportResult(TransportStatus.TransientFailure, "backend_unavailable"),
            "expired" => new TransportResult(TransportStatus.Expired, "subscription_expired"),
            _         => new PushNotSent(TransportStatus.Skipped, "skipped"),
        });
    }
}

internal static class WireBindings
{
    internal const string Owner = "users/wire-subscriber";
    internal const string Merchant = "merchants/acme";
    internal const string Key = "wire-fixture";

    internal static string OwnerFor(string provider) => provider == "partner" ? Merchant : Owner;

    internal static void Register(IServiceCollection services, params string[] providers) {
        foreach (var provider in providers) {
            services.AddKeyedSingleton<IPushRegistrationValidator>(provider, new WireRegistration());
        }
    }

    internal static async Task EnrollAsync(IServiceProvider services, string[] providers, string[]? topics = null) {
        var executor = services.GetRequiredService<IRequestExecutor>();
        foreach (var provider in providers) {
            var row = await executor.StartAsync<AddPushSubscriptionRequest, SchemataPushSubscription?>(
                new(OwnerFor(provider), provider, Key, Registration: new(new("https://wire.example.test/"), Topics: topics)), services, default);
            if (row is null) throw new InvalidOperationException("Wire fixture enrollment was not applied.");
        }
    }

    private sealed class WireRegistration : IPushRegistrationValidator
    {
        public void Validate(string key, PushBindingMaterial binding, IReadOnlyDictionary<string, string?>? metadata) {
            if (key != Key || binding.Address != "https://wire.example.test/") throw new InvalidOperationException("Unexpected wire fixture binding.");
        }
    }
}

internal sealed class AllowWireMembership : IPushSubscriptionMembershipPolicy
{
    public ValueTask AuthorizeJoinAsync(ClaimsPrincipal? principal, string owner, string provider,
        IReadOnlyList<string> channels, IReadOnlyList<string> topics, CancellationToken ct = default) =>
        owner == WireBindings.OwnerFor(provider) && channels.Count == 0 && topics.SequenceEqual(["news"])
            ? ValueTask.CompletedTask : throw new PermissionDeniedException();
}

public sealed class StandardSendControlPolicy(bool requireMerchantPermission = false) : IPushControlPolicy
{
    public ValueTask AuthorizeAsync(ClaimsPrincipal? principal, SendPushRequest request, CancellationToken ct = default) {
        if (request.Notification.Target is CustomTarget custom
         && custom.Params.TryGetValue("forbidden", out var value)
         && !string.IsNullOrEmpty(value)) {
            throw new PermissionDeniedException();
        }

        if (request.Notification.Target is FixedTarget fixedTarget) {
            var owner = principal?.FindFirst("sub")?.Value;
            if (!string.IsNullOrEmpty(owner)
             && fixedTarget.Endpoints.Any(e => e.Subscription.StartsWith("users/", StringComparison.Ordinal)
                                            && !e.Subscription.StartsWith(owner + "/", StringComparison.Ordinal))) {
                throw new PermissionDeniedException();
            }
        }

        if (request.Notification.Target is RecipientTarget { Subject: WireBindings.Merchant } && !requireMerchantPermission) {
            throw new PermissionDeniedException();
        }
        if (requireMerchantPermission) {
            if (principal?.HasClaim("permission", "merchants.acme.notify") != true) {
                throw new PermissionDeniedException();
            }
        }

        return ValueTask.CompletedTask;
    }
}

public sealed class AllowTestBroadcast : IPushAudiencePolicy
{
    public ValueTask AuthorizeAsync(SendPushRequest request, CancellationToken ct = default) => ValueTask.CompletedTask;
}

public sealed class PersonalSubscriptionPolicy(Func<string, string, IReadOnlyDictionary<string, string?>?, bool>? predicate = null)
    : IPushSubscriptionControlPolicy
{
    public ValueTask AuthorizeCreateAsync(
        ClaimsPrincipal?                      principal,
        string                                owner,
        string                                providerKey,
        IReadOnlyDictionary<string, string?>? metadata,
        CancellationToken                     ct = default
    ) {
        if (metadata is not null && (metadata.ContainsKey("p256dh") || metadata.ContainsKey("auth") || metadata.ContainsKey("signing_key"))) {
            throw new PermissionDeniedException();
        }

        if (predicate is not null && !predicate(owner, providerKey, metadata)) {
            throw new PermissionDeniedException();
        }

        return ValueTask.CompletedTask;
    }
}
