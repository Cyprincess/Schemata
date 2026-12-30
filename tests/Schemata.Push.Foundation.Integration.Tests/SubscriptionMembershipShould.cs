using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Exceptions;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;
using Xunit;

namespace Schemata.Push.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class SubscriptionMembershipShould
{
    private const string Owner = "owners/application";
    private const string Browser = "webpush";
    private const string Address = "https://push.example.test/device";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Owner_And_Delegate_Change_Independent_Relationships_Without_Rebinding(bool linq) {
        var admitted = true;
        await using var host = await CustomPushSubscriptionShould.Host.CreateAsync(linq, services => {
            Configure(services, (_, _, _, _, _) => admitted ? ValueTask.CompletedTask : throw new PermissionDeniedException());
            services.AddScoped<IPushOwnerResolver, DelegateOwner>();
        }, useOwner: true);
        await using var client = host.Services.CreateAsyncScope();
        var manager = client.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
        var original = Assert.IsAssignableFrom<SchemataPushSubscription>(await manager.AddAsync(Owner, Browser, "firefox",
            new() { ["webpush.browser"] = "Mozilla" }, registration: new(new(Address))));
        var sibling = Assert.IsAssignableFrom<SchemataPushSubscription>(await manager.AddAsync(Owner, Browser, "edge",
            new() { ["webpush.browser"] = "MsEdge" }, registration: new(new(Address + "2"))));
        var reference = Assert.IsType<string>(original.CanonicalName);
        var owner = Caller(Owner);
        var actor = Caller("users/operator", new Claim("delegated", Owner));

        var joined = await manager.JoinChannelAsync(owner, reference, original.BindingVersion, original.Timestamp, "ops");
        Assert.Equal(["ops"], joined.Channels);
        Assert.NotEqual(original.Timestamp, joined.Timestamp);
        var duplicate = await manager.JoinChannelAsync(owner, reference, original.BindingVersion, original.Timestamp, "ops");
        Assert.Equal(joined.Timestamp, duplicate.Timestamp);
        var subscribed = await manager.SubscribeTopicAsync(actor, reference, joined.BindingVersion, joined.Timestamp, "ops");
        Assert.Equal(["ops"], subscribed.Topics);
        Assert.Equal(["ops"], subscribed.Channels);
        await Assert.ThrowsAsync<NotFoundException>(() => manager.LeaveChannelAsync(Caller("owners/other"), reference,
            subscribed.BindingVersion, subscribed.Timestamp, "ops").AsTask());

        admitted = false;
        await Assert.ThrowsAsync<PermissionDeniedException>(() => manager.JoinChannelAsync(actor, reference,
            subscribed.BindingVersion, subscribed.Timestamp, "ops").AsTask());
        var left = await manager.LeaveChannelAsync(owner, reference, subscribed.BindingVersion, subscribed.Timestamp, "ops");
        Assert.Empty(left.Channels);
        Assert.Equal(["ops"], left.Topics);
        Assert.Equal(original.BindingVersion, left.BindingVersion);
        var absent = await manager.LeaveChannelAsync(owner, reference, subscribed.BindingVersion, subscribed.Timestamp, "ops");
        Assert.Equal(left.Timestamp, absent.Timestamp);
        var unsubscribed = await manager.UnsubscribeTopicAsync(actor, reference, left.BindingVersion, left.Timestamp, "ops");
        Assert.Empty(unsubscribed.Topics);
        Assert.NotEqual(left.Timestamp, unsubscribed.Timestamp);

        await using var reader = host.Services.CreateAsyncScope();
        var rows = await ListAsync(reader.ServiceProvider.GetRequiredService<IPushSubscriptionManager>());
        var persisted = Assert.Single(rows, row => row.Uid == original.Uid);
        var untouched = Assert.Single(rows, row => row.Uid == sibling.Uid);
        Assert.Equal(unsubscribed.Timestamp, persisted.Timestamp);
        Assert.Equal(original.BindingVersion, persisted.BindingVersion);
        Assert.Empty(persisted.Topics);
        Assert.Empty(persisted.Channels);
        Assert.Equal("Mozilla", persisted.Metadata!["webpush.browser"]);
        Assert.Equal(sibling.Timestamp, untouched.Timestamp);
        Assert.Empty(untouched.Channels);
        Assert.Empty(untouched.Topics);
    }

    [Fact]
    public async Task Same_Scope_List_Refreshes_Memberships_And_Binding_For_Conditional_Changes() {
        await using var host = await CustomPushSubscriptionShould.Host.CreateAsync(linq: false,
            services => Configure(services, (_, _, _, _, _) => ValueTask.CompletedTask), useOwner: true, caseInsensitiveAddress: true);
        await using var scope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
        await manager.AddAsync(Owner, Browser, "device", registration: new(new(Address)));

        var first = Assert.Single(await ListAsync(manager));
        var reference = Assert.IsType<string>(first.CanonicalName);
        var owner = Caller(Owner);
        Assert.Empty(first.Channels);

        var joined = await manager.JoinChannelAsync(owner, reference, first.BindingVersion, first.Timestamp, "ops");
        var afterJoin = Assert.Single(await ListAsync(manager));
        Assert.Equal(["ops"], afterJoin.Channels);
        Assert.Equal(first.BindingVersion, afterJoin.BindingVersion);
        Assert.NotEqual(first.Timestamp, afterJoin.Timestamp);
        Assert.Equal(joined.Timestamp, afterJoin.Timestamp);

        var subscribed = await manager.SubscribeTopicAsync(owner, reference, afterJoin.BindingVersion, afterJoin.Timestamp, "news");
        var afterSubscribe = Assert.Single(await ListAsync(manager));
        Assert.Equal(["news"], afterSubscribe.Topics);
        Assert.Equal(["ops"], afterSubscribe.Channels);
        Assert.Equal(subscribed.Timestamp, afterSubscribe.Timestamp);

        var rebound = await manager.RebindAsync(Owner, reference, afterSubscribe.BindingVersion, afterSubscribe.Timestamp,
            new(new(Address + "-replacement"), ["replacement"]));
        var afterRebind = Assert.Single(await ListAsync(manager));
        Assert.Equal(first.Uid, afterRebind.Uid);
        Assert.NotEqual(first.BindingVersion, afterRebind.BindingVersion);
        Assert.Equal((rebound.BindingVersion, rebound.Timestamp), (afterRebind.BindingVersion, afterRebind.Timestamp));
        Assert.Equal(["replacement"], afterRebind.Channels);
        Assert.Empty(afterRebind.Topics);

        var left = await manager.LeaveChannelAsync(owner, reference, afterRebind.BindingVersion, afterRebind.Timestamp, "replacement");
        var current = Assert.Single(await ListAsync(manager));
        Assert.Equal((rebound.BindingVersion, left.Timestamp), (current.BindingVersion, current.Timestamp));
        Assert.Empty(current.Channels);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Competing_Changes_Cannot_Overwrite_The_Other_Relationship(bool linq) {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = guard.Token;
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await CustomPushSubscriptionShould.Host.CreateAsync(linq, services => {
            Configure(services, async (_, _, _, topics, token) => {
                if (!topics.Contains("news")) return;
                seen.TrySetResult();
                await release.Task.WaitAsync(token);
            });
        }, useOwner: true);
        await using var scope = host.Services.CreateAsyncScope();
        await using var competingScope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
        var competitor = competingScope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
        var original = Assert.IsAssignableFrom<SchemataPushSubscription>(await manager.AddAsync(Owner, Browser, "device", ct: ct,
            registration: new(new(Address))));
        var reference = Assert.IsType<string>(original.CanonicalName);
        var owner = Caller(Owner);
        var losing = competitor.SubscribeTopicAsync(owner, reference, original.BindingVersion, original.Timestamp, "news", ct).AsTask();
        PushSubscriptionInfo winner;
        try {
            await seen.Task.WaitAsync(ct);
            winner = await manager.JoinChannelAsync(owner, reference, original.BindingVersion, original.Timestamp, "ops", ct);
        } finally {
            release.TrySetResult();
        }
        await Assert.ThrowsAsync<AbortedException>(() => losing);
        var persisted = Assert.Single(await ListAsync(manager));
        Assert.Equal(["ops"], persisted.Channels);
        Assert.Empty(persisted.Topics);
        Assert.Equal(winner.Timestamp, persisted.Timestamp);
        Assert.Equal(original.BindingVersion, persisted.BindingVersion);
        await Assert.ThrowsAsync<AbortedException>(() => manager.SubscribeTopicAsync(owner, reference, original.BindingVersion,
            original.Timestamp, "news", ct).AsTask());
        await Assert.ThrowsAsync<AbortedException>(() => manager.LeaveChannelAsync(owner, reference, Guid.NewGuid(),
            winner.Timestamp, "ops", ct).AsTask());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Validates_Additions_With_The_Enrollment_Limits_Before_Changing_The_Set(bool linq) {
        await using var host = await CustomPushSubscriptionShould.Host.CreateAsync(linq, services => {
            Configure(services, (_, _, _, _, _) => ValueTask.CompletedTask);
            services.Configure<PushSubscriptionOptions>(options => {
                options.MaxIdentifierLength = 4;
                options.MaxMembers = 2;
            });
        });
        await using var scope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
        var original = Assert.IsAssignableFrom<SchemataPushSubscription>(await manager.AddAsync(Owner, Browser, "device",
            registration: new(new(Address), ["界界界界"], ["ops"])));
        var reference = Assert.IsType<string>(original.CanonicalName);
        var owner = Caller(Owner);

        foreach (var invalid in new[] { " ", "abcde" }) {
            await Assert.ThrowsAsync<InvalidArgumentException>(() => manager.SubscribeTopicAsync(owner, reference,
                original.BindingVersion, original.Timestamp, invalid).AsTask());
        }
        var exact = await manager.JoinChannelAsync(owner, reference, original.BindingVersion, original.Timestamp, "abc");
        Assert.Equal(["界界界界", "abc"], exact.Channels);
        var caseDistinct = await manager.SubscribeTopicAsync(owner, reference, exact.BindingVersion, exact.Timestamp, "Ops");
        Assert.Equal(["ops", "Ops"], caseDistinct.Topics);
        await Assert.ThrowsAsync<InvalidArgumentException>(() => manager.SubscribeTopicAsync(owner, reference,
            caseDistinct.BindingVersion, caseDistinct.Timestamp, "a").AsTask());
        var persisted = Assert.Single(await ListAsync(manager));
        Assert.Equal(caseDistinct.Timestamp, persisted.Timestamp);
        Assert.Equal(["界界界界", "abc"], persisted.Channels);
        Assert.Equal(["ops", "Ops"], persisted.Topics);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Current_Identifier_Limit_Applies_To_Retained_Members_And_Allows_Removing_The_Offender(bool linq) {
        var maxLength = 8;
        await using var host = await CustomPushSubscriptionShould.Host.CreateAsync(linq, services => {
            Configure(services, (_, _, _, _, _) => ValueTask.CompletedTask);
            services.Configure<PushSubscriptionOptions>(options => options.MaxIdentifierLength = maxLength);
        });
        await using var enrollment = host.Services.CreateAsyncScope();
        var original = Assert.IsAssignableFrom<SchemataPushSubscription>(await enrollment.ServiceProvider
            .GetRequiredService<IPushSubscriptionManager>().AddAsync(Owner, Browser, "device",
                registration: new(new(Address), ["finance"], ["finance", "ops"])));
        var reference = Assert.IsType<string>(original.CanonicalName);
        var owner = Caller(Owner);

        maxLength = 4;
        await using var instance = host.OpenInstance();
        await using var scope = instance.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
        await Assert.ThrowsAsync<InvalidArgumentException>(() => manager.SubscribeTopicAsync(owner, reference,
            original.BindingVersion, original.Timestamp, "new").AsTask());
        await Assert.ThrowsAsync<InvalidArgumentException>(() => manager.UnsubscribeTopicAsync(owner, reference,
            original.BindingVersion, original.Timestamp, "ops").AsTask());

        var replay = await manager.SubscribeTopicAsync(owner, reference, original.BindingVersion, original.Timestamp, "ops");
        Assert.Equal(original.Timestamp, replay.Timestamp);
        await using (var reader = instance.CreateAsyncScope()) {
            var unchanged = Assert.Single(await ListAsync(reader.ServiceProvider.GetRequiredService<IPushSubscriptionManager>()));
            Assert.Equal(original.Timestamp, unchanged.Timestamp);
            Assert.Equal(["finance", "ops"], unchanged.Topics);
        }

        var changed = await manager.UnsubscribeTopicAsync(owner, reference, original.BindingVersion, original.Timestamp, "finance");
        Assert.NotEqual(original.Timestamp, changed.Timestamp);
        Assert.Equal(original.BindingVersion, changed.BindingVersion);
        await using var readback = instance.CreateAsyncScope();
        var persisted = Assert.Single(await ListAsync(readback.ServiceProvider.GetRequiredService<IPushSubscriptionManager>()));
        Assert.Equal(changed.Timestamp, persisted.Timestamp);
        Assert.Equal(["ops"], persisted.Topics);
        Assert.Equal(["finance"], persisted.Channels);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejects_Removals_That_Leave_An_Oversized_Set_Without_Writing(bool linq) {
        var tightened = false;
        await using var host = await CustomPushSubscriptionShould.Host.CreateAsync(linq, services => {
            Configure(services, (_, _, _, _, _) => ValueTask.CompletedTask);
            services.Configure<PushSubscriptionOptions>(options => {
                if (!tightened) return;
                options.MaxIdentifierLength = 4;
                options.MaxMembers = 2;
            });
        });
        await using var enrollment = host.Services.CreateAsyncScope();
        var original = Assert.IsAssignableFrom<SchemataPushSubscription>(await enrollment.ServiceProvider
            .GetRequiredService<IPushSubscriptionManager>().AddAsync(Owner, Browser, "device",
                registration: new(new(Address), ["a", "b", "界界界界", "abc"])));
        var reference = Assert.IsType<string>(original.CanonicalName);
        var owner = Caller(Owner);

        tightened = true;
        await using var instance = host.OpenInstance();
        await using var scope = instance.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
        await Assert.ThrowsAsync<InvalidArgumentException>(() => manager.LeaveChannelAsync(owner, reference,
            original.BindingVersion, original.Timestamp, "a").AsTask());

        var replay = await manager.LeaveChannelAsync(owner, reference, original.BindingVersion, original.Timestamp, "none");
        Assert.Equal(original.Timestamp, replay.Timestamp);
        var persisted = Assert.Single(await ListAsync(manager));
        Assert.Equal(original.Timestamp, persisted.Timestamp);
        Assert.Equal(["a", "b", "界界界界", "abc"], persisted.Channels);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Membership_Does_Not_Reset_Protocol_State_Or_Restore_A_Retired_Endpoint(bool linq) {
        await using var host = await CustomPushSubscriptionShould.Host.CreateAsync(linq,
            services => Configure(services, (_, _, _, _, _) => ValueTask.CompletedTask), useOwner: true);
        await using var scope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
        var row = Assert.IsAssignableFrom<SchemataPushSubscription>(await manager.AddAsync(Owner, Browser, "device",
            registration: new(new(Address))));
        var reference = Assert.IsType<string>(row.CanonicalName);
        var paused = await manager.UpdateStateAsync(Owner, reference, row.BindingVersion, row.Timestamp, "paused");
        var state = Assert.IsType<string>(Assert.Single(await ListAsync(manager)).ProtectedState);
        var joined = await manager.JoinChannelAsync(Caller(Owner), reference, paused.BindingVersion, paused.Timestamp, "ops");
        Assert.Equal(state, Assert.Single(await ListAsync(manager)).ProtectedState);

        await manager.RemoveAsync(Owner, reference, joined.BindingVersion, joined.Timestamp);
        await Assert.ThrowsAsync<NotFoundException>(() => manager.SubscribeTopicAsync(Caller(Owner), reference,
            joined.BindingVersion, joined.Timestamp, "ops").AsTask());
        Assert.Empty(await ListAsync(manager));
    }

    private static void Configure(IServiceCollection services,
        Func<ClaimsPrincipal?, string, IReadOnlyList<string>, IReadOnlyList<string>, CancellationToken, ValueTask> admit) {
        var policy = new Mock<IPushSubscriptionMembershipPolicy>(MockBehavior.Strict);
        policy.Setup(p => p.AuthorizeJoinAsync(It.IsAny<ClaimsPrincipal?>(), Owner, Browser,
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Returns((ClaimsPrincipal? principal, string owner, string _, IReadOnlyList<string> channels,
                IReadOnlyList<string> topics, CancellationToken ct) => admit(principal, owner, channels, topics, ct));
        services.AddSingleton(policy.Object);
        services.AddKeyedSingleton(Browser, Mock.Of<IPushRegistrationValidator>());
    }

    private static async Task<List<SchemataPushSubscription>> ListAsync(IPushSubscriptionManager manager) {
        var subscriptions = new List<SchemataPushSubscription>();
        await foreach (var subscription in manager.GetForOwnerAsync(Owner)) subscriptions.Add(subscription);
        return subscriptions;
    }

    private static ClaimsPrincipal Caller(string subject, params Claim[] claims) =>
        new(new ClaimsIdentity([new Claim("sub", subject), ..claims], "Test"));

    private sealed class DelegateOwner : IPushOwnerResolver
    {
        public string? Resolve(ClaimsPrincipal? principal) =>
            principal?.FindFirst("delegated")?.Value ?? principal?.FindFirst("sub")?.Value;
    }
}
