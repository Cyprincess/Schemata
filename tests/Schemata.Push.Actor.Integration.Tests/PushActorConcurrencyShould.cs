using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Dispatch;
using Schemata.Push.Actor.Integration.Tests.Fixtures;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Models;
using Xunit;

namespace Schemata.Push.Actor.Integration.Tests;

public class PushActorConcurrencyShould
{
    private const int Concurrency = 24;

    [Fact]
    public async Task Concurrent_Adds_To_Same_Triple_Create_Exactly_One_Row_When_Actor_Bridge_Is_Installed() {
        await using var harness = await PushActorConcurrencyHarness.BuildAsync<SchemataPushSubscription>();
        var tasks = Enumerable.Range(0, Concurrency)
            .Select(_ => SendAsync<CreatePushControlRequest, PushSubscriptionInfo?>(harness, new(Caller(), "email", "primary")))
            .ToArray();
        var results = (await Task.WhenAll(tasks)).Select(result => Assert.IsType<PushSubscriptionInfo>(result)).ToArray();

        Assert.Single(results.Select(result => result.Uid).Distinct());
        var subscriptions = await SubscriptionRows(harness);
        var persisted = Assert.Single(subscriptions);
        Assert.NotEqual(Guid.Empty, persisted.BindingVersion);
        Assert.All(results, result => {
            Assert.Equal(persisted.Uid, result.Uid);
            Assert.Equal(persisted.CanonicalName, result.CanonicalName);
            Assert.Equal(persisted.Provider, result.Provider);
        });
    }

    [Fact]
    public async Task Concurrent_Restores_Of_Same_Triple_Leave_One_Row_With_Rotated_BindingVersion() {
        await using var harness = await PushActorConcurrencyHarness.BuildAsync<SchemataPushSubscription>();
        await SendAsync<CreatePushControlRequest, PushSubscriptionInfo?>(harness, new(Caller(), "email", "primary"));
        var seeded          = Assert.Single(await SubscriptionRows(harness));
        var originalUid     = seeded.Uid;
        var originalVersion = seeded.BindingVersion;
        Assert.NotEqual(Guid.Empty, originalVersion);

        await SendAsync<DeletePushControlRequest, Unit>(harness, new(Caller(), seeded.CanonicalName, seeded.BindingVersion, seeded.Timestamp));

        var tasks = Enumerable.Range(0, Concurrency)
            .Select(_ => SendAsync<CreatePushControlRequest, PushSubscriptionInfo?>(harness, new(Caller(), "email", "primary")))
            .ToArray();
        var results = (await Task.WhenAll(tasks)).Select(result => Assert.IsType<PushSubscriptionInfo>(result)).ToArray();

        Assert.All(results, result => Assert.Equal(originalUid, result.Uid));
        var persisted = Assert.Single(await SubscriptionRows(harness));
        Assert.Equal(originalUid, persisted.Uid);
        Assert.Null(persisted.DeleteTime);
        Assert.NotEqual(Guid.Empty, persisted.BindingVersion);
        Assert.NotEqual(originalVersion, persisted.BindingVersion);
    }


    [Fact]
    public async Task Concurrent_Removes_Of_The_Same_Subscription_Are_Serialized_By_The_Actor() {
        await using var harness = await PushActorConcurrencyHarness.BuildAsync<SchemataPushSubscription>();

        var seeded = Assert.IsType<PushSubscriptionInfo>(await SendAsync<CreatePushControlRequest, PushSubscriptionInfo?>(
            harness, new(Caller(), "email", "primary")));

        var tasks = Enumerable.Range(0, Concurrency)
            .Select(_ => SendAsync<DeletePushControlRequest, Unit>(harness, new(Caller(), seeded.CanonicalName, seeded.BindingVersion, seeded.Timestamp)))
            .ToArray();
        await Task.WhenAll(tasks);

        var rows = await SubscriptionRows(harness);
        Assert.Single(rows);
        Assert.NotNull(rows[0].DeleteTime);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Different_Subscription_Completes_While_The_First_Actor_Turn_Is_Held() {
        await using var harness = await PushActorConcurrencyHarness.BuildAsync<SchemataPushSubscription>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = TimeSpan.FromSeconds(10);
        await using var scope = harness.Root.CreateAsyncScope();
        var first = scope.ServiceProvider.GetRequiredService<IRequestExecutor>()
            .ExecuteAsync<AddPushSubscriptionRequest, SchemataPushSubscription?>(
                new("owners/one", "email", "primary"), new(scope.ServiceProvider), null,
                async (handler, request, context, ct) => {
                    Assert.NotSame(scope.ServiceProvider, context.ServiceProvider);
                    entered.SetResult();
                    await release.Task;
                    return await handler.HandleAsync(request, context, ct);
                }, default);
        try {
            await entered.Task.WaitAsync(deadline);
            var second = await SendAsync<CreatePushControlRequest, PushSubscriptionInfo?>(
                harness, new(Caller(), "email", "secondary")).WaitAsync(deadline);
            Assert.NotNull(second);
            Assert.Equal("secondary", Assert.Single(await SubscriptionRows(harness)).ProviderKey);
            Assert.False(first.IsCompleted);
        } finally {
            release.TrySetResult();
        }
        Assert.NotNull(await first.WaitAsync(deadline));
        Assert.Equal(["primary", "secondary"], (await SubscriptionRows(harness)).Select(row => row.ProviderKey).OrderBy(key => key));
    }

    private static async Task<TResponse> SendAsync<TRequest, TResponse>(PushActorConcurrencyHarness harness, TRequest request)
        where TRequest : IRequest<TResponse> {
        await using var scope = harness.Root.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IRequestDispatcher>().SendAsync<TRequest, TResponse>(request);
    }

    private static ClaimsPrincipal Caller() => new(new ClaimsIdentity([
        new Claim("sub", "owners/one"),
        new Claim("permission", PushPolicies.Create),
        new Claim("permission", PushPolicies.List),
        new Claim("permission", PushPolicies.Delete),
    ], "Test"));

    private static async Task<List<SchemataPushSubscription>> SubscriptionRows(
        PushActorConcurrencyHarness harness
    ) {
        await using var scope   = harness.Root.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TestDbContext<SchemataPushSubscription>>().Subscriptions.ToListAsync();
    }
}