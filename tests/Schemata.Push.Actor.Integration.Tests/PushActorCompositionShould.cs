using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Dispatch;
using Schemata.Push.Actor.Integration.Tests.Fixtures;
using Schemata.Push.Foundation.Commands;
using Schemata.Abstractions.Entities;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;
using Xunit;

namespace Schemata.Push.Actor.Integration.Tests;

public sealed class PushActorCompositionShould
{
    [Fact]
    [Trait("Layer", "Integration")]
    public async Task UseActor_Routes_An_Add_For_The_Selected_Subscription_Type() {
        await using var harness = await PushActorConcurrencyHarness.BuildAsync<ActorSubscription>();
        await using var scope = harness.Root.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var result = Assert.IsType<ActorSubscription>(await services.GetRequiredService<IRequestExecutor>()
            .ExecuteAsync<AddPushSubscriptionRequest, SchemataPushSubscription?>(
                new("owners/one", "email", "application-device"), new(services), null,
                (handler, request, context, ct) => {
                    Assert.NotSame(services, context.ServiceProvider);
                    return handler.HandleAsync(request, context, ct);
                }, default));

        var row = await services.GetRequiredService<TestDbContext<ActorSubscription>>().Subscriptions.SingleAsync();
        Assert.Equal(result.Uid, row.Uid);
        Assert.StartsWith("actorSubscriptions/", row.CanonicalName);
        Assert.Equal("application-device", row.ProviderKey);
    }

    [CanonicalName("actorSubscriptions/{actor_subscription}")]
    public sealed class ActorSubscription : SchemataPushSubscription;

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Direct_Handler_Invocation_Does_Not_Wait_For_The_Dispatch_Route() {
        await using var harness = await PushActorConcurrencyHarness.BuildAsync<SchemataPushSubscription>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = TimeSpan.FromSeconds(10);
        var request = new AddPushSubscriptionRequest("owners/one", "email", "primary");
        await using var caller = harness.Root.CreateAsyncScope();
        var queued = caller.ServiceProvider.GetRequiredService<IRequestExecutor>()
            .ExecuteAsync<AddPushSubscriptionRequest, SchemataPushSubscription?>(request, new(caller.ServiceProvider), null,
                async (handler, input, context, ct) => {
                    Assert.NotSame(caller.ServiceProvider, context.ServiceProvider);
                    entered.SetResult();
                    await release.Task;
                    return await handler.HandleAsync(input, context, ct);
                }, default);
        SchemataPushSubscription? direct;
        try {
            await entered.Task.WaitAsync(deadline);
            await using var other = harness.Root.CreateAsyncScope();
            direct = await other.ServiceProvider.GetRequiredService<IRequestHandler<AddPushSubscriptionRequest, SchemataPushSubscription?>>()
                .HandleAsync(request, new(other.ServiceProvider)).WaitAsync(deadline);
            Assert.NotNull(direct);
        } finally {
            release.TrySetResult();
        }
        Assert.Equal(direct.Uid, (await queued.WaitAsync(deadline))?.Uid);
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task List_Continues_Through_Subscriptions_Created_With_The_Actor_Bridge() {
        await using var harness = await PushActorConcurrencyHarness.BuildAsync<SchemataPushSubscription>();
        using var scope = harness.Root.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "owners/one")], "Test"));
        var first = Assert.IsType<PushSubscriptionInfo>(await dispatcher.SendAsync<CreatePushControlRequest, PushSubscriptionInfo?>(
            new(principal, "email", "first")));
        var second = Assert.IsType<PushSubscriptionInfo>(await dispatcher.SendAsync<CreatePushControlRequest, PushSubscriptionInfo?>(
            new(principal, "email", "second")));

        var page = await dispatcher.SendAsync<ListPushControlRequest, PushSubscriptionPage<PushSubscriptionInfo>>(
            new(principal, "email", 1));
        var head = Assert.Single(page.Subscriptions);
        Assert.NotNull(page.NextPageToken);
        Assert.NotEmpty(page.NextPageToken);
        var last = await dispatcher.SendAsync<ListPushControlRequest, PushSubscriptionPage<PushSubscriptionInfo>>(
            new(principal, "email", 1, page.NextPageToken));
        var tail = Assert.Single(last.Subscriptions);

        Assert.Equal(new[] { first.Uid, second.Uid }.Order(), new[] { head.Uid, tail.Uid }.Order());
        Assert.Null(last.NextPageToken);
    }

}
