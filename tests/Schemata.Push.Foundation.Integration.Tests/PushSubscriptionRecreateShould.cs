using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Foundation.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Push.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
public abstract class PushSubscriptionRecreateShould
{
    protected abstract IPushSubscriptionFixture CreateFixture(
        bool nameAdvisor = true,
        bool blockCreate = false,
        bool blockUndelete = false,
        bool blockRemove = false);

    [Fact]
    public async Task Recreate_ForARetainedTriple_UndeletesTheExistingRow() {
        var fixture = CreateFixture();
        await fixture.InitializeAsync();
        try {
            var created = Assert.IsAssignableFrom<SchemataPushSubscription>(await fixture.AddAsync(
                new("users/1", "fcm", "token-1", new Dictionary<string, string?> { ["endpoint"] = "alpha" })));
            var uid     = created.Uid;
            var version = created.BindingVersion;
            Assert.NotEqual(Guid.Empty, version);

            await fixture.RemoveAsync(new("users/1", created.CanonicalName!, created.BindingVersion, created.Timestamp));

            var retained = await fixture.SubscriptionsAsync();
            Assert.Single(retained);
            Assert.NotNull(retained[0].DeleteTime);
            Assert.Equal(version, retained[0].BindingVersion);

            var restored = Assert.IsAssignableFrom<SchemataPushSubscription>(await fixture.AddAsync(
                new("users/1", "fcm", "token-1", new Dictionary<string, string?> { ["endpoint"] = "beta" })));

            Assert.Equal(uid, restored.Uid);
            Assert.NotEqual(Guid.Empty, restored.BindingVersion);
            Assert.NotEqual(version, restored.BindingVersion);

            var rows = await fixture.SubscriptionsAsync();
            var row  = Assert.Single(rows);
            Assert.Equal(uid, row.Uid);
            Assert.Equal(restored.BindingVersion, row.BindingVersion);
            Assert.Null(row.DeleteTime);
            Assert.Null(row.PurgeTime);
            Assert.NotNull(row.Metadata);
            Assert.Equal("beta", row.Metadata["endpoint"]);
        } finally {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Add_WhenCreateIsBlocked_ReturnsNullWithoutPersistingARow() {
        var fixture = CreateFixture(blockCreate: true);
        await fixture.InitializeAsync();
        try {
            var added = await fixture.AddAsync(new("owners/alice", "blocked", "endpoint-1"));

            Assert.Null(added);
            var rows = await fixture.SubscriptionsAsync();
            Assert.Empty(rows);
        } finally {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Recreate_WhenUndeleteIsBlocked_ReturnsNullAndRetainsDeletion() {
        var fixture = CreateFixture(blockUndelete: true);
        await fixture.InitializeAsync();
        try {
            var created = Assert.IsAssignableFrom<SchemataPushSubscription>(await fixture.AddAsync(
                new("owners/alice", "blocked", "endpoint-1", new Dictionary<string, string?> { ["endpoint"] = "alpha" })));
            var uid     = created.Uid;
            var version = created.BindingVersion;
            Assert.NotEqual(Guid.Empty, version);

            await fixture.RemoveAsync(new("owners/alice", created.CanonicalName!, version, created.Timestamp));
            var deletedAt = Assert.Single(await fixture.SubscriptionsAsync()).DeleteTime;
            Assert.NotNull(deletedAt);

            fixture.BlockUndelete();

            var restored = await fixture.AddAsync(
                new("owners/alice", "blocked", "endpoint-1", new Dictionary<string, string?> { ["endpoint"] = "beta" }));

            Assert.Null(restored);
            var row = Assert.Single(await fixture.SubscriptionsAsync());
            Assert.Equal(uid, row.Uid);
            Assert.Equal(deletedAt, row.DeleteTime);
            Assert.Equal(version, row.BindingVersion);
            Assert.NotNull(row.Metadata);
            Assert.Equal("alpha", row.Metadata["endpoint"]);
        } finally {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Remove_WhenBlocked_LeavesSubscriptionActiveWithOriginalBindingVersion() {
        var fixture = CreateFixture(blockRemove: true);
        await fixture.InitializeAsync();
        try {
            var created = Assert.IsAssignableFrom<SchemataPushSubscription>(await fixture.AddAsync(
                new("owners/alice", "fcm", "token-1", new Dictionary<string, string?> { ["endpoint"] = "alpha" })));
            var uid     = created.Uid;
            var version = created.BindingVersion;
            Assert.NotEqual(Guid.Empty, version);

            fixture.BlockRemove();
            await Assert.ThrowsAsync<FailedPreconditionException>(() =>
                fixture.RemoveAsync(new("owners/alice", created.CanonicalName!, version, created.Timestamp)));

            var row = Assert.Single(await fixture.SubscriptionsAsync());
            Assert.Equal(uid, row.Uid);
            Assert.Null(row.DeleteTime);
            Assert.Equal(version, row.BindingVersion);
        } finally {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Add_ForAnActiveTriple_ReturnsTheExistingRow() {
        var fixture = CreateFixture();
        await fixture.InitializeAsync();
        try {
            var created = Assert.IsAssignableFrom<SchemataPushSubscription>(await fixture.AddAsync(
                new("users/1", "fcm", "token-1", new Dictionary<string, string?> { ["endpoint"] = "alpha" })));
            var uid     = created.Uid;
            var version = created.BindingVersion;

            var repeated = Assert.IsAssignableFrom<SchemataPushSubscription>(await fixture.AddAsync(
                new("users/1", "fcm", "token-1", new Dictionary<string, string?> { ["endpoint"] = "beta" })));

            Assert.Equal(uid, repeated.Uid);
            Assert.Equal(version, repeated.BindingVersion);

            var rows = await fixture.SubscriptionsAsync();
            var row  = Assert.Single(rows);
            Assert.Null(row.DeleteTime);
            Assert.Equal(version, row.BindingVersion);
            Assert.NotNull(row.Metadata);
            Assert.Equal("alpha", row.Metadata["endpoint"]);
        } finally {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Add_IgnoresCallerSuppliedBindingVersion_AndMintsFreshVersion() {
        var fixture = CreateFixture();
        await fixture.InitializeAsync();
        try {
            var supplied = Guid.NewGuid();
            var created  = await fixture.AddDirectAsync(new SchemataPushSubscription {
                Owner          = "users/1",
                Provider       = "fcm",
                ProviderKey    = "token-1",
                BindingVersion = supplied,
            });

            Assert.NotNull(created);
            Assert.NotEqual(Guid.Empty, created.BindingVersion);
            Assert.NotEqual(supplied, created.BindingVersion);

            var row = Assert.Single(await fixture.SubscriptionsAsync());
            Assert.Equal(created.BindingVersion, row.BindingVersion);
            Assert.NotEqual(supplied, row.BindingVersion);
        } finally {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Add_ForADistinctTriple_CreatesASecondRow() {
        var fixture = CreateFixture();
        await fixture.InitializeAsync();
        try {
            var first  = Assert.IsAssignableFrom<SchemataPushSubscription>(await fixture.AddAsync(new("users/1", "fcm", "token-1")));
            var second = Assert.IsAssignableFrom<SchemataPushSubscription>(await fixture.AddAsync(new("users/2", "fcm", "token-1")));

            Assert.NotEqual(Guid.Empty, first.BindingVersion);
            Assert.NotEqual(Guid.Empty, second.BindingVersion);
            Assert.NotEqual(first.BindingVersion, second.BindingVersion);

            var rows = await fixture.SubscriptionsAsync();
            Assert.Equal(2, rows.Count);
            Assert.All(rows, row => {
                Assert.Null(row.DeleteTime);
                Assert.NotEqual(Guid.Empty, row.BindingVersion);
            });
            Assert.Equal(2, rows.Select(r => r.BindingVersion).Distinct().Count());
        } finally {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Update_NonBindingFieldsOnly_PreservesBindingVersionAndIgnoresCallerSuppliedVersion() {
        var fixture = CreateFixture();
        await fixture.InitializeAsync();
        try {
            var created = Assert.IsAssignableFrom<SchemataPushSubscription>(await fixture.AddAsync(
                new("users/1", "webpush", "endpoint-1", new Dictionary<string, string?> { ["key"] = "v1" })));
            var uid       = created.Uid;
            var version   = created.BindingVersion;
            var timestamp = created.Timestamp;
            var spoofed   = Guid.NewGuid();

            var outcome = await fixture.UpdateAsync(uid, entity => {
                entity.Metadata       = new Dictionary<string, string?> { ["key"] = "v2" };
                entity.DisplayName    = "Rotated Keys";
                entity.BindingVersion = spoofed;
            });

            Assert.Equal(MutationResult.Applied, outcome);
            var row = Assert.Single(await fixture.SubscriptionsAsync());
            Assert.Equal(uid, row.Uid);
            Assert.Equal(version, row.BindingVersion);
            Assert.NotEqual(spoofed, row.BindingVersion);
            Assert.NotEqual(timestamp, row.Timestamp);
            Assert.Equal("Rotated Keys", row.DisplayName);
            Assert.NotNull(row.Metadata);
            Assert.Equal("v2", row.Metadata["key"]);
        } finally {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Update_OwnerChangeAndRoundTripToOriginalOwner_RotatesBindingVersionEachTime() {
        var fixture = CreateFixture();
        await fixture.InitializeAsync();
        try {
            var created = Assert.IsAssignableFrom<SchemataPushSubscription>(
                await fixture.AddAsync(new("users/1", "fcm", "token-1")));
            var uid = created.Uid;
            var v1  = created.BindingVersion;

            var firstOutcome = await fixture.UpdateAsync(uid, entity => {
                entity.Owner          = "users/2";
                entity.BindingVersion = v1;
            });
            Assert.Equal(MutationResult.Applied, firstOutcome);
            var v2 = Assert.Single(await fixture.SubscriptionsAsync()).BindingVersion;
            Assert.NotEqual(Guid.Empty, v2);
            Assert.NotEqual(v1, v2);

            var secondOutcome = await fixture.UpdateAsync(uid, entity => {
                entity.Owner          = "users/1";
                entity.BindingVersion = v1;
            });
            Assert.Equal(MutationResult.Applied, secondOutcome);
            var finalRow = Assert.Single(await fixture.SubscriptionsAsync());
            var v3       = finalRow.BindingVersion;
            Assert.Equal("users/1", finalRow.Owner);
            Assert.NotEqual(Guid.Empty, v3);
            Assert.NotEqual(v2, v3);
            Assert.NotEqual(v1, v3);
        } finally {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Update_ProviderProviderKeyOrCanonicalNameChange_RotatesBindingVersion() {
        var fixture = CreateFixture();
        await fixture.InitializeAsync();
        try {
            var created = Assert.IsAssignableFrom<SchemataPushSubscription>(
                await fixture.AddAsync(new("users/1", "fcm", "token-1")));
            var uid = created.Uid;
            var v1  = created.BindingVersion;

            Assert.Equal(MutationResult.Applied, await fixture.UpdateAsync(uid, e => e.Provider = "apns"));
            var v2 = Assert.Single(await fixture.SubscriptionsAsync()).BindingVersion;
            Assert.NotEqual(v1, v2);

            Assert.Equal(MutationResult.Applied, await fixture.UpdateAsync(uid, e => e.ProviderKey = "token-2"));
            var v3 = Assert.Single(await fixture.SubscriptionsAsync()).BindingVersion;
            Assert.NotEqual(v2, v3);

            Assert.Equal(MutationResult.Applied,
                await fixture.UpdateAsync(uid, e => e.CanonicalName = "pushSubscriptions/renamed"));
            var v4 = Assert.Single(await fixture.SubscriptionsAsync()).BindingVersion;
            Assert.NotEqual(v3, v4);
        } finally {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Update_WhenRowIsMissing_BlocksMutation() {
        var fixture = CreateFixture();
        await fixture.InitializeAsync();
        try {
            var outcome = await fixture.UpdateDetachedAsync(new SchemataPushSubscription {
                Uid           = Guid.NewGuid(),
                Name          = "ghost",
                CanonicalName = "pushSubscriptions/ghost",
                Owner         = "users/1",
                Provider      = "fcm",
                ProviderKey   = "token-ghost",
            });

            Assert.Equal(MutationResult.NoWrite, outcome);
            Assert.Empty(await fixture.SubscriptionsAsync());
        } finally {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Remove_ForAnActiveTriple_RetainsTheRowSoftDeleted() {
        var fixture = CreateFixture();
        await fixture.InitializeAsync();
        try {
            var created = Assert.IsAssignableFrom<SchemataPushSubscription>(
                await fixture.AddAsync(new("users/1", "fcm", "token-1")));
            var version = created.BindingVersion;

            await fixture.RemoveAsync(new("users/1", created.CanonicalName!, created.BindingVersion, created.Timestamp));

            var rows = await fixture.SubscriptionsAsync();
            var row  = Assert.Single(rows);
            Assert.NotNull(row.DeleteTime);
            Assert.Equal(version, row.BindingVersion);
        } finally {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Add_WithoutANameAdvisor_FailsWithTheMissingNameContract() {
        var fixture = CreateFixture(nameAdvisor: false);
        await fixture.InitializeAsync();
        try {
            var exception = await Assert.ThrowsAsync<ValidationException>(() =>
                fixture.AddAsync(new("users/1", "fcm", "token-1")));

            var violations = exception.Details!.OfType<BadRequestDetail>().Single().FieldViolations;
            Assert.NotNull(violations);
            var violation = Assert.Single(violations);
            Assert.Equal("name", violation.Field);
        } finally {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Add_WithANameAdvisor_UsesTheAdvisorChosenName() {
        var fixture = CreateFixture();
        await fixture.InitializeAsync();
        try {
            var created = await fixture.AddAsync(new("users/1", "fcm", "token-1"));

            Assert.NotNull(created);
            Assert.Equal("subscription-1", created.Name);
            Assert.Equal("pushSubscriptions/subscription-1", created.CanonicalName);
            Assert.NotEqual(Guid.Empty, created.BindingVersion);
        } finally {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task ConcurrentAdds_ForANewTriple_LeaveOneDurableRow() {
        var fixture = CreateFixture();
        await fixture.InitializeAsync();
        try {
            var attempts = await Task.WhenAll(
                TryAddAsync(fixture, new("users/1", "fcm", "token-1", new() { ["endpoint"] = "first" })),
                TryAddAsync(fixture, new("users/1", "fcm", "token-1", new() { ["endpoint"] = "second" })));

            Assert.All(attempts, AssertAllowedConflict);
            var row = Assert.Single(await fixture.SubscriptionsAsync());
            Assert.Equal("users/1", row.Owner);
            Assert.Equal("fcm", row.Provider);
            Assert.Equal("token-1", row.ProviderKey);
            Assert.NotEqual(Guid.Empty, row.BindingVersion);
        } finally {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task ConcurrentAdds_ForARetainedTriple_LeaveOneRestoredRow() {
        var fixture = CreateFixture();
        await fixture.InitializeAsync();
        try {
            var created = Assert.IsAssignableFrom<SchemataPushSubscription>(
                await fixture.AddAsync(new("users/1", "fcm", "token-1")));
            var originalVersion = created.BindingVersion;
            await fixture.RemoveAsync(new("users/1", created.CanonicalName!, created.BindingVersion, created.Timestamp));

            var attempts = await Task.WhenAll(
                TryAddAsync(fixture, new("users/1", "fcm", "token-1", new() { ["endpoint"] = "first" })),
                TryAddAsync(fixture, new("users/1", "fcm", "token-1", new() { ["endpoint"] = "second" })));

            Assert.All(attempts, AssertAllowedConflict);
            var row = Assert.Single(await fixture.SubscriptionsAsync());
            Assert.Null(row.DeleteTime);
            Assert.Null(row.PurgeTime);
            Assert.NotEqual(Guid.Empty, row.BindingVersion);
            Assert.NotEqual(originalVersion, row.BindingVersion);
        } finally {
            await fixture.DisposeAsync();
        }
    }

    private static async Task<Exception?> TryAddAsync(IPushSubscriptionFixture fixture, AddPushSubscriptionRequest request) {
        try {
            await fixture.AddAsync(request);
            return null;
        } catch (Exception exception) {
            return exception;
        }
    }

    private static void AssertAllowedConflict(Exception? error) {
        Assert.True(error is null or AlreadyExistsException or AbortedException, error?.ToString());
    }
}
