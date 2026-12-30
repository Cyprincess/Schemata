using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Dispatch;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;
using Xunit;

namespace Schemata.Push.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class DefaultPushSubscriptionManagerShould
{
    [Fact]
    public async Task Add_Exact_Triple_Exists_Returns_Existing_Without_Writing() {
        var exact = Subscription("owners/one", "email", "one");
        exact.Uid            = Guid.NewGuid();
        exact.BindingVersion = Guid.NewGuid();
        exact.Name           = "one";
        exact.CanonicalName = "pushSubscriptions/one";
        exact.Metadata      = new() { ["locale"] = "en" };
        exact.Timestamp     = Guid.NewGuid();
        exact.DisplayName   = "Primary";
        exact.DisplayNames  = new() { ["en"] = "Primary" };
        exact.Description   = "Description";
        exact.Descriptions  = new() { ["en"] = "Description" };
        exact.DeleteTime    = null;
        exact.PurgeTime     = null;
        exact.CreateTime    = new DateTime(2024, 12, 1, 1, 2, 3, DateTimeKind.Utc);
        exact.UpdateTime    = new DateTime(2024, 12, 2, 1, 2, 3, DateTimeKind.Utc);
        var rows = new[] {
            Subscription("owners/two", "email", "one"),
            Subscription("owners/one", "sms", "one"),
            Subscription("owners/one", "email", "two"),
            exact,
        };
        var repository = new Mock<IRepository<SchemataPushSubscription>>();
        var transaction = new Mock<IUnitOfWork>();
        transaction.Setup(unit => unit.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        repository.Setup(value => value.Begin(IsolationLevel.Serializable)).Returns(transaction.Object);
        repository.Setup(value => value.SingleOrDefaultAsync<SchemataPushSubscription>(
                             It.IsAny<Func<IQueryable<SchemataPushSubscription>, IQueryable<SchemataPushSubscription>>>(),
                             It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<SchemataPushSubscription>, IQueryable<SchemataPushSubscription>> query,
                            CancellationToken _, QueryOptions _) =>
                      ValueTask.FromResult<SchemataPushSubscription?>(query(rows.AsQueryable()).SingleOrDefault()));
        var owner = CreateMutation();
        using var services = BuildServices(repository.Object, owner);
        var manager = services.GetRequiredService<IPushSubscriptionManager>();

        var expectedVersion = exact.BindingVersion;
        var result          = await manager.AddAsync("owners/one", "email", "one");

        Assert.NotNull(result);
        Assert.Equal((exact.Uid, expectedVersion, "pushSubscriptions/one"), (result.Uid, result.BindingVersion, result.CanonicalName));
        owner.Verify(value => value.CreateAsync(
                         It.IsAny<SchemataPushSubscription>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()),
                     Times.Never);
    }


    [Fact]
    public async Task Add_WhenCreateIsBlocked_ReturnsNull() {
        var repository = new Mock<IRepository<SchemataPushSubscription>>();
        var transaction = new Mock<IUnitOfWork>();
        repository.Setup(value => value.Begin(IsolationLevel.Serializable)).Returns(transaction.Object);
        repository.Setup(value => value.SingleOrDefaultAsync<SchemataPushSubscription>(
                             It.IsAny<Func<IQueryable<SchemataPushSubscription>, IQueryable<SchemataPushSubscription>>>(),
                             It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(ValueTask.FromResult<SchemataPushSubscription?>(null));
        var owner = CreateMutation();
        owner.Setup(value => value.CreateAsync(
                         It.IsAny<SchemataPushSubscription>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(MutationResult.NoWrite);
        using var services = BuildServices(repository.Object, owner);
        var manager = services.GetRequiredService<IPushSubscriptionManager>();

        var result = await manager.AddAsync("owners/one", "email", "one");

        Assert.Null(result);
        transaction.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }


    [Fact]
    public async Task Exists_Queries_Exact_Triple() {
        var rows = new[] {
            Subscription("owners/one", "email", "two"),
            Subscription("owners/one", "email", "one"),
        };
        var repository = new Mock<IRepository<SchemataPushSubscription>>();
        repository.Setup(value => value.AnyAsync<SchemataPushSubscription>(
                             It.IsAny<Func<IQueryable<SchemataPushSubscription>, IQueryable<SchemataPushSubscription>>>(),
                             It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<SchemataPushSubscription>, IQueryable<SchemataPushSubscription>> query,
                            CancellationToken _, QueryOptions _) => new(query(rows.AsQueryable()).Any()));
        using var services = BuildServices(repository.Object);
        var manager = services.GetRequiredService<IPushSubscriptionManager>();

        Assert.True(await manager.ExistsAsync("owners/one", "email", "one"));
        Assert.False(await manager.ExistsAsync("owners/one", "sms", "one"));
    }

    [Fact]
    public async Task Remove_Missing_Reference_Does_Not_Write() {
        var repository = new Mock<IRepository<SchemataPushSubscription>>();
        repository.Setup(value => value.FirstOrDefaultAsync<SchemataPushSubscription>(
                             It.IsAny<Func<IQueryable<SchemataPushSubscription>, IQueryable<SchemataPushSubscription>>>(),
                             It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(ValueTask.FromResult<SchemataPushSubscription?>(null));
        var owner = CreateMutation();
        using var services = BuildServices(repository.Object, owner);
        var manager = services.GetRequiredService<IPushSubscriptionManager>();

        await manager.RemoveAsync("owners/one", "pushSubscriptions/one", Guid.NewGuid(), Guid.NewGuid());

        owner.Verify(value => value.DeleteAsync(
                         It.IsAny<SchemataPushSubscription>(),
                         It.IsAny<IUnitOfWork?>(),
                         It.IsAny<Operations>(),
                         It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetForOwner_Applies_Owner_And_Optional_Provider() {
        var rows = new[] {
            Subscription("owners/one", "email", "one"),
            Subscription("owners/one", "sms", "two"),
            Subscription("owners/two", "email", "three"),
        };
        var repository = new Mock<IRepository<SchemataPushSubscription>>();
        repository.Setup(value => value.ListAsync<SchemataPushSubscription>(
                             It.IsAny<Func<IQueryable<SchemataPushSubscription>, IQueryable<SchemataPushSubscription>>>(),
                             It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<SchemataPushSubscription>, IQueryable<SchemataPushSubscription>> query,
                            CancellationToken ct, QueryOptions _) => ToAsync(query(rows.AsQueryable()).ToList(), ct));
        using var services = BuildServices(repository.Object);
        var manager = services.GetRequiredService<IPushSubscriptionManager>();

        var all = await CollectAsync(manager.GetForOwnerAsync("owners/one"));
        var email = await CollectAsync(manager.GetForOwnerAsync("owners/one", "email"));

        Assert.Equal(2, all.Count);
        Assert.Single(email);
        Assert.Equal("one", email[0].ProviderKey);
    }

    [Fact]
    public async Task GetForOwner_Materializes_Repository_Rows_Before_Consumer_Exits() {
        var stream = new TrackingAsyncEnumerable([
            Subscription("owners/one", "email", "one"),
            Subscription("owners/one", "email", "two"),
            Subscription("owners/one", "email", "three"),
        ]);
        var repository = new Mock<IRepository<SchemataPushSubscription>>();
        repository.Setup(value => value.ListAsync<SchemataPushSubscription>(
                             It.IsAny<Func<IQueryable<SchemataPushSubscription>, IQueryable<SchemataPushSubscription>>>(),
                             It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(stream);
        using var services = BuildServices(repository.Object);
        var manager = services.GetRequiredService<IPushSubscriptionManager>();

        await foreach (var row in manager.GetForOwnerAsync("owners/one")) {
            Assert.Equal("one", row.ProviderKey);
            Assert.True(stream.Disposed);
            Assert.Equal(4, stream.MoveNextCalls);
            return;
        }
        Assert.Fail("The first subscription did not reach the consumer.");
    }

    [Theory]
    [InlineData(0, 25)]
    [InlineData(101, 100)]
    public async Task List_Applies_The_Default_And_Maximum_Page_Size(int requested, int count) {
        var rows = Enumerable.Range(1, 101).Reverse().Select(index => new SchemataPushSubscription {
            Uid = new Guid(index, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
            Owner = "owners/one",
            Provider = "email",
        }).ToArray();
        var repository = new Mock<IRepository<SchemataPushSubscription>>();
        repository.Setup(value => value.ListAsync<SchemataPushSubscription>(
                             It.IsAny<Func<IQueryable<SchemataPushSubscription>, IQueryable<SchemataPushSubscription>>>(),
                             It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<SchemataPushSubscription>, IQueryable<SchemataPushSubscription>> query,
                            CancellationToken ct, QueryOptions _) => ToAsync(query(rows.AsQueryable()), ct));
        using var services = BuildServices(repository.Object);
        using var scope = services.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        var page = await dispatcher.SendAsync<GetPushSubscriptionsQuery, PushSubscriptionPage<SchemataPushSubscription>>(
            new("owners/one", "email", requested));
        Assert.Equal(rows.OrderBy(row => row.Uid).Take(count).Select(row => row.Uid), page.Subscriptions.Select(row => row.Uid));
        Assert.NotNull(page.NextPageToken);

        var continuation = await dispatcher.SendAsync<GetPushSubscriptionsQuery, PushSubscriptionPage<SchemataPushSubscription>>(
            new("owners/one", "email", requested, page.NextPageToken));
        Assert.Equal(rows.OrderBy(row => row.Uid).Skip(count).Take(count).Select(row => row.Uid),
            continuation.Subscriptions.Select(row => row.Uid));
        Assert.Equal(101 - count > count, continuation.NextPageToken is not null);
    }

    [Fact]
    public async Task Reject_A_Negative_Page_Size_Before_Reading_The_Repository() {
        using var services = BuildServices(new Mock<IRepository<SchemataPushSubscription>>(MockBehavior.Strict).Object);
        using var scope = services.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        await Assert.ThrowsAsync<InvalidArgumentException>(() =>
            dispatcher.SendAsync<GetPushSubscriptionsQuery, PushSubscriptionPage<SchemataPushSubscription>>(new("owners/one", PageSize: -1)));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public async Task Reject_Invalid_Offsets_In_A_Protected_Continuation(int skip) {
        using var services = BuildServices(new Mock<IRepository<SchemataPushSubscription>>(MockBehavior.Strict).Object);
        using var scope = services.CreateScope();
        var provider = scope.ServiceProvider;
        var protector = provider.GetRequiredService<IDataProtectionProvider>().CreateProtector(PushConstants.SubscriptionPageTokenPurpose);
        var token = ProtectedContinuation.Encode(protector, new { Owner = "owners/one", Provider = "email", Skip = skip });

        await Assert.ThrowsAsync<InvalidArgumentException>(() => provider.GetRequiredService<IRequestDispatcher>()
            .SendAsync<GetPushSubscriptionsQuery, PushSubscriptionPage<SchemataPushSubscription>>(new("owners/one", "email", PageToken: token)));
    }

    private static Mock<IResourceMutation<SchemataPushSubscription>> CreateMutation() {
        var mutation = new Mock<IResourceMutation<SchemataPushSubscription>>();
        mutation.Setup(m => m.CreateAsync(
                    It.IsAny<SchemataPushSubscription>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(MutationResult.Applied);
        mutation.Setup(m => m.DeleteAsync(
                    It.IsAny<SchemataPushSubscription>(),
                    It.IsAny<IUnitOfWork?>(),
                    It.IsAny<Operations>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(MutationResult.Applied);
        return mutation;
    }

    private static ServiceProvider BuildServices(
        IRepository<SchemataPushSubscription>              repository,
        Mock<IResourceMutation<SchemataPushSubscription>>? owner = null
    ) {
        return new ServiceCollection()
              .AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
              .AddSingleton(repository)
              .AddSingleton((owner ?? CreateMutation()).Object)
              .AddSchemataPush()
              .BuildServiceProvider();
    }

    private static SchemataPushSubscription Subscription(string owner, string provider, string key) {
        return new() { Owner = owner, Provider = provider, ProviderKey = key };
    }

    private static async Task<List<T>> CollectAsync<T>(IAsyncEnumerable<T> source) {
        var result = new List<T>();
        await foreach (var item in source) {
            result.Add(item);
        }

        return result;
    }

    private static async IAsyncEnumerable<T> ToAsync<T>(
        IEnumerable<T>                           source,
        [EnumeratorCancellation] CancellationToken ct = default
    ) {
        foreach (var item in source) {
            ct.ThrowIfCancellationRequested();
            yield return item;
        }

        await Task.CompletedTask;
    }

    private sealed class TrackingAsyncEnumerable(IReadOnlyList<SchemataPushSubscription> rows)
        : IAsyncEnumerable<SchemataPushSubscription>, IAsyncEnumerator<SchemataPushSubscription>
    {
        private int _index = -1;

        public int MoveNextCalls { get; private set; }
        public bool Disposed { get; private set; }

        public SchemataPushSubscription Current => rows[_index];

        public IAsyncEnumerator<SchemataPushSubscription> GetAsyncEnumerator(CancellationToken ct = default) {
            return this;
        }

        public ValueTask<bool> MoveNextAsync() {
            MoveNextCalls++;
            return ValueTask.FromResult(++_index < rows.Count);
        }

        public ValueTask DisposeAsync() {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
