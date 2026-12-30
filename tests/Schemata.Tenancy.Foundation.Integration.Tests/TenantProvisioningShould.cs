using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Schemata.Abstractions.Entities;
using Schemata.Entity.Repository;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using static Schemata.Tenancy.Foundation.Integration.Tests.Fixtures.TenancyTestHost;
using Xunit;

namespace Schemata.Tenancy.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class TenantProvisioningShould
{
    [Fact]
    public async Task Create_Stages_Tenant_Through_Mutation_Owner() {
        var tenant         = Tenant("acme");
        var tenantMutation = Mutation<SchemataTenant>();
        var completion     = new TaskCompletionSource<MutationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        tenantMutation.Setup(value => value.CreateAsync(tenant, null, cancellation.Token)).Returns(completion.Task);
        using var provider = CreateProvider(tenantMutation: tenantMutation);

        var pending = Manager(provider).CreateAsync(tenant, cancellation.Token).AsTask();
        try {
            Assert.False(pending.IsCompleted);
            tenantMutation.Verify(value => value.CreateAsync(tenant, null, cancellation.Token), Times.Once);
        } finally {
            completion.TrySetResult(MutationResult.Applied);
        }

        await pending.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Update_Commits_Tenant_Then_Evicts_Cache() {
        var tenant         = Tenant("acme");
        var tenants        = new Mock<IRepository<SchemataTenant>>();
        var cache          = new Mock<ITenantProviderCache>();
        var tenantMutation = Mutation<SchemataTenant>();
        var commitStarted   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCommit     = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var evictionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowEviction   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unit = CommittingUnit(beforeSinks: async () => {
            commitStarted.TrySetResult();
            await allowCommit.Task.WaitAsync(TimeSpan.FromSeconds(10));
        });
        tenants.Setup(value => value.Begin()).Returns(unit.Object);
        cache.Setup(value => value.RemoveAsync(tenant.Uid.ToString())).Returns(() => {
            evictionStarted.TrySetResult();
            return new ValueTask(allowEviction.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        });
        using var provider = CreateProvider(tenants, cache: cache, tenantMutation: tenantMutation);

        var update = Manager(provider).UpdateAsync(tenant, CancellationToken.None).AsTask();
        try {
            await commitStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            tenantMutation.Verify(value => value.UpdateAsync(tenant, unit.Object, Operations.Update, CancellationToken.None), Times.Once);
            Assert.False(evictionStarted.Task.IsCompleted);
            allowCommit.TrySetResult();
            await evictionStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(update.IsCompleted);
        } finally {
            allowCommit.TrySetResult();
            allowEviction.TrySetResult();
        }

        await update.WaitAsync(TimeSpan.FromSeconds(10));
        unit.Verify(value => value.CommitAsync(CancellationToken.None), Times.Once);
        cache.Verify(value => value.RemoveAsync(tenant.Uid.ToString()), Times.Once);
    }

    [Fact]
    public async Task Delete_Without_Hosts_Still_Evicts_The_Tenant_Provider() {
        var tenant = new SchemataTenant { Uid = Guid.NewGuid() };
        var hosts = new Mock<IRepository<SchemataTenantHost>>(MockBehavior.Strict);
        var tenants = new Mock<IRepository<SchemataTenant>>();
        var cache = new Mock<ITenantProviderCache>();
        var unit = CommittingUnit();
        tenants.Setup(value => value.Begin()).Returns(unit.Object);
        hosts.Setup(value => value.Join(unit.Object));
        hosts.Setup(value => value.ListAsync(
            It.IsAny<Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>>>(),
            It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>())).Returns(ToAsync<SchemataTenantHost>([]));
        using var provider = CreateProvider(tenants, hosts, cache);

        await Manager(provider).DeleteAsync(tenant, CancellationToken.None);

        cache.Verify(value => value.RemoveAsync(tenant.Uid.ToString()), Times.Once);
    }

    [Theory]
    [InlineData("acme.test", false)]
    [InlineData("a.test", true)]
    public async Task Delete_Removes_Hosts_And_Tenant_Atomically_Then_Evicts_Cache(string name, bool identified) {
        var tenant         = Tenant("acme");
        var host           = new SchemataTenantHost {
            Uid = identified ? Guid.NewGuid() : Guid.Empty, Parent = tenant.CanonicalName, Host = name,
        };
        var tenants        = new Mock<IRepository<SchemataTenant>>();
        var hosts          = new Mock<IRepository<SchemataTenantHost>>();
        var cache          = new Mock<ITenantProviderCache>();
        var tenantMutation = Mutation<SchemataTenant>();
        var hostMutation   = Mutation<SchemataTenantHost>();
        var committed      = false;
        var hostRemoved    = false;
        var tenantRemoved  = false;
        var unit = CommittingUnit(() => {
            Assert.True(hostRemoved);
            Assert.True(tenantRemoved);
            committed = true;
        });
        tenants.Setup(value => value.Begin()).Returns(unit.Object);
        hosts.Setup(value => value.ListAsync(
                        It.IsAny<Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>>>(),
                        It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
             .Returns(ToAsync([host]));
        hostMutation.Setup(value => value.DeleteAsync(host, unit.Object, It.IsAny<Operations>(), It.IsAny<CancellationToken>()))
                    .Callback(() => hostRemoved = true)
                    .ReturnsAsync(MutationResult.Applied);
        tenantMutation.Setup(value => value.DeleteAsync(tenant, unit.Object, It.IsAny<Operations>(), It.IsAny<CancellationToken>()))
                      .Callback(() => tenantRemoved = true)
                      .ReturnsAsync(MutationResult.Applied);
        cache.Setup(value => value.RemoveAsync(tenant.Uid.ToString()))
             .Callback(() => Assert.True(committed));
        using var provider = CreateProvider(tenants, hosts, cache, tenantMutation, hostMutation);

        await Manager(provider).DeleteAsync(tenant, CancellationToken.None);

        hosts.Verify(value => value.Join(unit.Object), Times.Once);
        tenants.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
        hosts.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
        unit.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
        cache.Verify(value => value.RemoveAsync(tenant.Uid.ToString()), Times.Once);
    }

    [Fact]
    public async Task SetDisplayName_Assigns_Value_In_Place() {
        var tenant = Tenant("acme");
        var tenants = new Mock<IRepository<SchemataTenant>>();
        var cache = new Mock<ITenantProviderCache>();
        var mutation = Mutation<SchemataTenant>();
        var committed = false;
        var unit = CommittingUnit(() => committed = true);
        tenants.Setup(value => value.Begin()).Returns(unit.Object);
        mutation.Setup(value => value.UpdateAsync(tenant, unit.Object, Operations.Update, It.IsAny<CancellationToken>()))
                .Callback(() => Assert.Equal("Acme Europe", tenant.DisplayName))
                .ReturnsAsync(MutationResult.Applied);
        cache.Setup(value => value.RemoveAsync(tenant.Uid.ToString())).Callback(() => Assert.True(committed));
        using var provider = CreateProvider(tenants, cache: cache, tenantMutation: mutation);

        await Manager(provider).SetDisplayNameAsync(tenant, "Acme Europe", CancellationToken.None);

        Assert.Equal("Acme Europe", tenant.DisplayName);
        mutation.Verify(value => value.UpdateAsync(tenant, unit.Object, Operations.Update, It.IsAny<CancellationToken>()), Times.Once);
        unit.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
        cache.Verify(value => value.RemoveAsync(tenant.Uid.ToString()), Times.Once);
    }

    [Fact]
    public async Task SetDisplayNames_Assigns_Nonempty_Map_And_Collapses_Empty_Map() {
        var tenant = Tenant("acme");
        var names = new Dictionary<string, string?> { ["en"] = "Acme", ["fr"] = null };
        var tenants = new Mock<IRepository<SchemataTenant>>();
        var cache = new Mock<ITenantProviderCache>();
        var mutation = Mutation<SchemataTenant>();
        var commits = 0;
        var unit = CommittingUnit(() => commits++);
        tenants.Setup(value => value.Begin()).Returns(unit.Object);
        cache.Setup(value => value.RemoveAsync(tenant.Uid.ToString())).Callback(() => Assert.Equal(1, commits));
        using var provider = CreateProvider(tenants, cache: cache, tenantMutation: mutation);
        var manager = Manager(provider);

        await manager.SetDisplayNamesAsync(tenant, names, CancellationToken.None);

        var assigned = Assert.IsType<Dictionary<string, string?>>(tenant.DisplayNames);
        Assert.Equal("Acme", assigned["en"]);
        Assert.True(assigned.ContainsKey("fr"));
        Assert.Null(assigned["fr"]);

        mutation.Verify(value => value.UpdateAsync(tenant, unit.Object, Operations.Update, It.IsAny<CancellationToken>()), Times.Once);
        unit.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
        cache.Verify(value => value.RemoveAsync(tenant.Uid.ToString()), Times.Once);
        mutation.Invocations.Clear();
        unit.Invocations.Clear();
        cache.Invocations.Clear();
        unit = CommittingUnit(() => commits++);
        tenants.Setup(value => value.Begin()).Returns(unit.Object);
        mutation.Setup(value => value.UpdateAsync(tenant, unit.Object, Operations.Update, It.IsAny<CancellationToken>()))
                .Callback(() => Assert.Null(tenant.DisplayNames))
                .ReturnsAsync(MutationResult.Applied);
        cache.Setup(value => value.RemoveAsync(tenant.Uid.ToString())).Callback(() => Assert.Equal(2, commits));
        await manager.SetDisplayNamesAsync(tenant, [], CancellationToken.None);

        Assert.Null(tenant.DisplayNames);
        mutation.Verify(value => value.UpdateAsync(tenant, unit.Object, Operations.Update, It.IsAny<CancellationToken>()), Times.Once);
        unit.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
        cache.Verify(value => value.RemoveAsync(tenant.Uid.ToString()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Display_Setter_NoWrite_Does_Not_Evict(bool localized) {
        var tenant = Tenant("acme");
        var tenants = new Mock<IRepository<SchemataTenant>>();
        var cache = new Mock<ITenantProviderCache>();
        var mutation = Mutation<SchemataTenant>();
        var unit = CommittingUnit();
        tenants.Setup(value => value.Begin()).Returns(unit.Object);
        mutation.Setup(value => value.UpdateAsync(tenant, unit.Object, Operations.Update, It.IsAny<CancellationToken>()))
                .ReturnsAsync(MutationResult.NoWrite);
        using var provider = CreateProvider(tenants, cache: cache, tenantMutation: mutation);
        var manager = Manager(provider);

        if (localized) {
            await manager.SetDisplayNamesAsync(tenant, [], CancellationToken.None);
            Assert.Null(tenant.DisplayNames);
        } else {
            await manager.SetDisplayNameAsync(tenant, "Acme Europe", CancellationToken.None);
            Assert.Equal("Acme Europe", tenant.DisplayName);
        }

        mutation.Verify(value => value.UpdateAsync(tenant, unit.Object, Operations.Update, It.IsAny<CancellationToken>()), Times.Once);
        unit.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
        unit.Verify(value => value.AddCommitSink(It.IsAny<int>(), It.IsAny<Func<CancellationToken, Task>>()), Times.Never);
        cache.Verify(value => value.RemoveAsync(It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Display_Setter_Failed_Commit_Propagates_Without_Eviction(bool localized) {
        var tenant = Tenant("acme");
        var tenants = new Mock<IRepository<SchemataTenant>>();
        var cache = new Mock<ITenantProviderCache>();
        var mutation = Mutation<SchemataTenant>();
        var unit = CommittingUnit();
        var failure = new InvalidOperationException("Commit failed");
        tenants.Setup(value => value.Begin()).Returns(unit.Object);
        unit.Setup(value => value.CommitAsync(It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        using var provider = CreateProvider(tenants, cache: cache, tenantMutation: mutation);
        var manager = Manager(provider);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () => {
            if (localized) {
                await manager.SetDisplayNamesAsync(tenant, [], CancellationToken.None);
            } else {
                await manager.SetDisplayNameAsync(tenant, "Acme Europe", CancellationToken.None);
            }
        });

        Assert.Same(failure, thrown);
        mutation.Verify(value => value.UpdateAsync(tenant, unit.Object, Operations.Update, It.IsAny<CancellationToken>()), Times.Once);
        unit.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
        cache.Verify(value => value.RemoveAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task SetHosts_Replaces_Existing_Rows_With_Normalized_Hosts() {
        var tenant         = Tenant("acme");
        var oldHost        = new SchemataTenantHost { Parent = tenant.CanonicalName, Host = "old.test" };
        var added          = new List<SchemataTenantHost>();
        var removed        = false;
        var hosts          = new Mock<IRepository<SchemataTenantHost>>();
        var tenants        = new Mock<IRepository<SchemataTenant>>();
        var tenantMutation = Mutation<SchemataTenant>();
        var hostMutation   = Mutation<SchemataTenantHost>();
        var unit = CommittingUnit(() => {
            Assert.True(removed);
            Assert.Equal(2, added.Count);
        });
        tenants.Setup(value => value.Begin()).Returns(unit.Object);
        var unrelated = new SchemataTenantHost { Parent = "tenants/other", Host = "other.test" };
        hosts.Setup(value => value.ListAsync(
                        It.IsAny<Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>>>(),
                        It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
             .Returns((Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>> query, CancellationToken _, QueryOptions _) =>
                 ToAsync(query(new[] { unrelated, oldHost }.AsQueryable())));
        hostMutation.Setup(value => value.DeleteAsync(oldHost, unit.Object, It.IsAny<Operations>(), It.IsAny<CancellationToken>()))
                    .Callback(() => removed = true)
                    .ReturnsAsync(MutationResult.Applied);
        hostMutation.Setup(value => value.CreateAsync(It.IsAny<SchemataTenantHost>(), unit.Object, It.IsAny<CancellationToken>()))
                    .Callback((SchemataTenantHost row, IUnitOfWork? _, CancellationToken _) => added.Add(row))
                    .ReturnsAsync(MutationResult.Applied);
        using var provider = CreateProvider(tenants, hosts, tenantMutation: tenantMutation, hostMutation: hostMutation);

        await Manager(provider).SetHostsAsync(
            tenant,
            [" One.TEST ", "", "two.test"],
            CancellationToken.None);

        Assert.True(removed);
        hostMutation.Verify(value => value.DeleteAsync(unrelated, unit.Object, It.IsAny<Operations>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(["one.test", "two.test"], added.Select(row => row.Host));
        Assert.All(added, row => Assert.Equal(tenant.CanonicalName, row.Parent));
        hosts.Verify(value => value.Join(unit.Object), Times.Once);
        unit.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SetHosts_Empty_Removes_Existing_Rows_Without_Adding_Replacements() {
        var tenant       = Tenant("acme");
        var oldHost      = new SchemataTenantHost { Parent = tenant.CanonicalName, Host = "old.test" };
        var hosts        = new Mock<IRepository<SchemataTenantHost>>(MockBehavior.Strict);
        var tenants      = new Mock<IRepository<SchemataTenant>>();
        var hostMutation = Mutation<SchemataTenantHost>();
        var unit         = CommittingUnit();
        var removed      = false;
        hostMutation.Setup(value => value.DeleteAsync(oldHost, unit.Object, It.IsAny<Operations>(), It.IsAny<CancellationToken>()))
                    .Callback(() => removed = true)
                    .ReturnsAsync(MutationResult.Applied);
        tenants.Setup(value => value.Begin()).Returns(unit.Object);
        hosts.Setup(value => value.Join(unit.Object));
        hosts.Setup(value => value.ListAsync(
                        It.IsAny<Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>>>(),
                        It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
             .Returns(ToAsync([oldHost]));
        using var provider = CreateProvider(tenants, hosts, hostMutation: hostMutation);

        await Manager(provider).SetHostsAsync(tenant, [], CancellationToken.None);

        Assert.True(removed);
        hostMutation.Verify(
            value => value.CreateAsync(It.IsAny<SchemataTenantHost>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        unit.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FindByTenantId_Returns_Only_Matching_Tenant() {
        var expected = Tenant("acme");
        var other    = Tenant("other");
        var tenants  = new Mock<IRepository<SchemataTenant>>();
        tenants.Setup(value => value.SingleOrDefaultAsync(
                          It.IsAny<Func<IQueryable<SchemataTenant>, IQueryable<SchemataTenant>>>(),
                          It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
               .Returns((Func<IQueryable<SchemataTenant>, IQueryable<SchemataTenant>> query, CancellationToken _, QueryOptions _) =>
                   ValueTask.FromResult<SchemataTenant?>(query(new[] { expected, other }.AsQueryable()).SingleOrDefault()));
        using var provider = CreateProvider(tenants);

        var result = await Manager(provider).FindByTenantId(expected.Uid, CancellationToken.None);

        Assert.Same(expected, result);
    }

    [Theory]
    [InlineData("example.test", "example.test", true)]
    [InlineData(" ACME.TEST ", "acme.test", false)]
    public async Task FindByHost_Resolves_The_Associated_Tenant(string input, string normalized, bool identified) {
        var expected = Tenant("acme");
        var other    = Tenant("other");
        var association = new SchemataTenantHost {
            Uid = identified ? Guid.NewGuid() : Guid.Empty, Parent = expected.CanonicalName, Host = normalized,
        };
        var hosts = new Mock<IRepository<SchemataTenantHost>>();
        hosts.Setup(value => value.SingleOrDefaultAsync(
                        It.IsAny<Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>>>(),
                        It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
             .Returns((Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>> query, CancellationToken _, QueryOptions _) =>
                 ValueTask.FromResult<SchemataTenantHost?>(query(new[] {
                     new SchemataTenantHost { Parent = other.CanonicalName, Host = "other.test" },
                     association,
                 }.AsQueryable()).SingleOrDefault()));
        var tenants = new Mock<IRepository<SchemataTenant>>();
        tenants.Setup(value => value.SingleOrDefaultAsync(
                          It.IsAny<Func<IQueryable<SchemataTenant>, IQueryable<SchemataTenant>>>(),
                          It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
               .Returns((Func<IQueryable<SchemataTenant>, IQueryable<SchemataTenant>> query, CancellationToken _, QueryOptions _) =>
                   ValueTask.FromResult<SchemataTenant?>(query(new[] { other, expected }.AsQueryable()).SingleOrDefault()));
        using var provider = CreateProvider(tenants, hosts);

        var result = await Manager(provider).FindByHost(input, CancellationToken.None);

        Assert.Same(expected, result);
    }

    [Fact]
    public async Task FindByHost_Unmatched_Host_Does_Not_Query_The_Tenant_Repository() {
        var hosts = new Mock<IRepository<SchemataTenantHost>>();
        hosts.Setup(value => value.SingleOrDefaultAsync(
                        It.IsAny<Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>>>(),
                        It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
             .Returns((Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>> query, CancellationToken _, QueryOptions _) =>
                 ValueTask.FromResult(query(new[] {
                     new SchemataTenantHost { Parent = "tenants/other", Host = "other.test" },
                 }.AsQueryable()).SingleOrDefault()));
        var tenants = new Mock<IRepository<SchemataTenant>>(MockBehavior.Strict);
        using var provider = CreateProvider(tenants, hosts);

        Assert.Null(await Manager(provider).FindByHost("missing.test", CancellationToken.None));
        hosts.Verify(value => value.SingleOrDefaultAsync(
            It.IsAny<Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>>>(),
            It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()), Times.Once);
        tenants.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task FindByHost_Blank_Returns_Null_Without_Querying_Repositories() {
        var tenants = new Mock<IRepository<SchemataTenant>>(MockBehavior.Strict);
        var hosts   = new Mock<IRepository<SchemataTenantHost>>(MockBehavior.Strict);
        using var provider = CreateProvider(tenants, hosts);

        var result = await Manager(provider).FindByHost(" ", CancellationToken.None);

        Assert.Null(result);
        hosts.Verify(value => value.SingleOrDefaultAsync(
                         It.IsAny<Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>>>(),
                         It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()), Times.Never);
        tenants.Verify(value => value.SingleOrDefaultAsync(
                           It.IsAny<Func<IQueryable<SchemataTenant>, IQueryable<SchemataTenant>>>(),
                           It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()), Times.Never);
    }

    [Fact]
    public async Task GetHosts_Returns_Associated_Nonblank_Hosts_In_Order() {
        var tenant = Tenant("acme");
        var rows = new[] {
            new SchemataTenantHost { Parent = tenant.CanonicalName, Host = "one.test" },
            new SchemataTenantHost { Parent = tenant.CanonicalName, Host = " " },
            new SchemataTenantHost { Parent = "other", Host = "other.test" },
            new SchemataTenantHost { Parent = tenant.CanonicalName, Host = "two.test" },
        };
        var hosts = new Mock<IRepository<SchemataTenantHost>>();
        hosts.Setup(value => value.ListAsync(
                        It.IsAny<Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>>>(),
                        It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
             .Returns((Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>> query, CancellationToken _, QueryOptions _) =>
                 ToAsync(query(rows.AsQueryable()).ToArray()));
        using var provider = CreateProvider(hosts: hosts);

        var result = await Manager(provider).GetHostsAsync(tenant, CancellationToken.None);

        Assert.Equal(new[] { "one.test", "two.test" }, result.ToArray());
    }

    [Fact]
    public async Task FindByTenantId_Defaults_To_PerScope_Reuse_And_Caches_Across_Scopes_When_Configured() {
        var expected = Tenant("acme");
        expected.DisplayName = "Acme";
        var clock   = new FakeTimeProvider(DateTimeOffset.Parse("2020-01-01T00:00:00Z"));
        var lookups = 0;
        var tenants = new Mock<IRepository<SchemataTenant>>();
        tenants.Setup(value => value.SingleOrDefaultAsync(
                          It.IsAny<Func<IQueryable<SchemataTenant>, IQueryable<SchemataTenant>>>(),
                          It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
               .Callback(() => lookups++)
               .ReturnsAsync(expected);

        // Default SnapshotCacheExpiration is TimeSpan.Zero: per-scope reuse only, authoritative across scopes.
        using var defaultProvider = CreateProvider(tenants);
        await using (var scope = defaultProvider.CreateAsyncScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
            var first   = await manager.FindByTenantId(expected.Uid, CancellationToken.None);
            var second  = await manager.FindByTenantId(expected.Uid, CancellationToken.None);
            Assert.Same(expected, first);
            Assert.NotNull(second);
            Assert.NotSame(expected, second);
            Assert.Equal("Acme", second.DisplayName);
        }

        await using (var nextScope = defaultProvider.CreateAsyncScope()) {
            var third = await nextScope.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>().FindByTenantId(expected.Uid, CancellationToken.None);
            Assert.Same(expected, third);
        }
        Assert.Equal(2, lookups);

        // Positive SnapshotCacheExpiration enables cloned cross-scope snapshots until TTL expiration.
        lookups = 0;
        using var shared = CreateProvider(tenants, configure: services => {
            services.AddSingleton<TimeProvider>(clock);
            services.Configure<SchemataTenancyOptions>(o => o.SnapshotCacheExpiration = TimeSpan.FromSeconds(30));
        });

        await using (var s1 = shared.CreateAsyncScope()) {
            var first = await s1.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>().FindByTenantId(expected.Uid, CancellationToken.None);
            Assert.Same(expected, first);
        }

        await using (var s2 = shared.CreateAsyncScope()) {
            var hit = await s2.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>().FindByTenantId(expected.Uid, CancellationToken.None);
            Assert.NotNull(hit);
            Assert.NotSame(expected, hit);
            Assert.Equal(expected.Uid, hit.Uid);
            Assert.Equal("Acme", hit.DisplayName);
        }
        Assert.Equal(1, lookups);

        clock.Advance(TimeSpan.FromSeconds(31));
        await using (var s3 = shared.CreateAsyncScope()) {
            Assert.Same(expected, await s3.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>().FindByTenantId(expected.Uid, CancellationToken.None));
        }
        Assert.Equal(2, lookups);
    }

    [Fact]
    public async Task Cached_Snapshot_Is_Isolated_From_Caller_Mutations_And_Failed_Commits() {
        var persisted = Tenant("acme");
        persisted.DisplayName  = "Original Name";
        persisted.DisplayNames = new() { ["en"] = "Original EN" };

        var tenants = new Mock<IRepository<SchemataTenant>>();
        tenants.Setup(value => value.SingleOrDefaultAsync(
                          It.IsAny<Func<IQueryable<SchemataTenant>, IQueryable<SchemataTenant>>>(),
                          It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
               .ReturnsAsync(persisted);
        var hosts = new Mock<IRepository<SchemataTenantHost>>();
        hosts.Setup(value => value.SingleOrDefaultAsync(
                        It.IsAny<Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>>>(),
                        It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
             .ReturnsAsync(new SchemataTenantHost { Parent = persisted.CanonicalName, Host = "acme.test" });

        var failingUnit = CommittingUnit();
        failingUnit.Setup(u => u.CommitAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("commit failed"));
        tenants.Setup(value => value.Begin()).Returns(failingUnit.Object);

        using var provider = CreateProvider(tenants, hosts, configure: services =>
            services.Configure<SchemataTenancyOptions>(o => o.SnapshotCacheExpiration = TimeSpan.FromSeconds(30)));

        SchemataTenant firstRead;
        await using (var warm = provider.CreateAsyncScope()) {
            var manager = warm.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
            firstRead = (await manager.FindByHost("acme.test", CancellationToken.None))!;
        }

        // Mutate the returned instance directly and run a failing SetDisplayName/SetDisplayNames commit.
        firstRead.DisplayName        = "Mutated Caller";
        firstRead.DisplayNames!["en"] = "Mutated Caller EN";
        await using (var failScope = provider.CreateAsyncScope()) {
            var manager = failScope.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                manager.SetDisplayNameAsync(firstRead, "Uncommitted Display", CancellationToken.None).AsTask());
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                manager.SetDisplayNamesAsync(firstRead, new() { ["en"] = "Uncommitted Localized" }, CancellationToken.None).AsTask());
        }

        await using (var verify = provider.CreateAsyncScope()) {
            var manager = verify.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
            var byId    = await manager.FindByTenantId(persisted.Uid, CancellationToken.None);
            var byHost  = await manager.FindByHost("acme.test", CancellationToken.None);

            Assert.NotNull(byId);
            Assert.NotNull(byHost);
            Assert.NotSame(firstRead, byId);
            Assert.NotSame(byId, byHost);
            Assert.Equal("Original Name", byId.DisplayName);
            Assert.Equal("Original EN", byId.DisplayNames!["en"]);
            Assert.Equal("Original Name", byHost.DisplayName);
            Assert.Equal("Original EN", byHost.DisplayNames!["en"]);
        }
    }

    [Fact]
    public async Task InFlight_Lookup_Does_Not_Resurrect_Invalidated_Tenant_Or_Host() {
        var initial = Tenant("acme");
        initial.DisplayName = "stale-value";
        var updated = new SchemataTenant { Uid = initial.Uid, Name = initial.Name, CanonicalName = initial.CanonicalName, DisplayName = "fresh-value" };
        var host    = new SchemataTenantHost { Parent = initial.CanonicalName, Host = "acme.test" };

        var idCalls     = 0;
        var idEntered   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idRelease   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostCalls   = 0;
        var hostEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tenants = new Mock<IRepository<SchemataTenant>>();
        tenants.Setup(value => value.SingleOrDefaultAsync(
                          It.IsAny<Func<IQueryable<SchemataTenant>, IQueryable<SchemataTenant>>>(),
                          It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
               .Returns(async (Func<IQueryable<SchemataTenant>, IQueryable<SchemataTenant>> _, CancellationToken _, QueryOptions _) => {
                   var call = Interlocked.Increment(ref idCalls);
                   if (call == 1) {
                       idEntered.TrySetResult();
                       await idRelease.Task;
                       return initial;
                   }

                   return updated;
               });
        var hosts = new Mock<IRepository<SchemataTenantHost>>();
        hosts.Setup(value => value.SingleOrDefaultAsync(
                        It.IsAny<Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>>>(),
                        It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
             .Returns(async (Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>> _, CancellationToken _, QueryOptions _) => {
                 var call = Interlocked.Increment(ref hostCalls);
                 if (call == 1) {
                     hostEntered.TrySetResult();
                     await hostRelease.Task;
                 }

                 return host;
             });
        hosts.Setup(value => value.ListAsync(
                        It.IsAny<Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>>>(),
                        It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
             .Returns(ToAsync([host]));

        var unit = CommittingUnit();
        tenants.Setup(value => value.Begin()).Returns(unit.Object);

        using var provider = CreateProvider(tenants, hosts, configure: services =>
            services.Configure<SchemataTenancyOptions>(o => o.SnapshotCacheExpiration = TimeSpan.FromSeconds(30)));

        // Delayed FindByTenantId overlaps UpdateAsync commit.
        var inFlightId = Task.Run(async () => {
            await using var s = provider.CreateAsyncScope();
            return await s.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>().FindByTenantId(initial.Uid, CancellationToken.None);
        });
        try {
            await idEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await using var writer = provider.CreateAsyncScope();
            await writer.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>().UpdateAsync(updated, CancellationToken.None);
        } finally {
            idRelease.TrySetResult();
        }

        Assert.Equal("stale-value", (await inFlightId.WaitAsync(TimeSpan.FromSeconds(10)))?.DisplayName);

        await using (var afterId = provider.CreateAsyncScope()) {
            var resolved = await afterId.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>().FindByTenantId(initial.Uid, CancellationToken.None);
            Assert.Equal("fresh-value", resolved!.DisplayName);
        }
        Assert.Equal(2, idCalls);

        // Delayed FindByHost overlaps SetHostsAsync commit.
        idCalls = 1; // next call is idCalls == 2 -> returns updated
        var inFlightHost = Task.Run(async () => {
            await using var s = provider.CreateAsyncScope();
            return await s.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>().FindByHost("acme.test", CancellationToken.None);
        });
        try {
            await hostEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await using var hostWriter = provider.CreateAsyncScope();
            await hostWriter.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>().SetHostsAsync(updated, ["acme.test"], CancellationToken.None);
        } finally {
            hostRelease.TrySetResult();
        }

        Assert.Equal("fresh-value", (await inFlightHost.WaitAsync(TimeSpan.FromSeconds(10)))?.DisplayName);

        await using (var afterHost = provider.CreateAsyncScope()) {
            var resolved = await afterHost.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>().FindByHost("acme.test", CancellationToken.None);
            Assert.Equal("fresh-value", resolved!.DisplayName);
        }
        Assert.Equal(2, hostCalls);
    }

    [Fact]
    public async Task Mutations_Invalidate_Both_Id_And_Host_Snapshots_Only_After_Commit() {
        var tenant = Tenant("acme");
        tenant.DisplayName = "before";
        SchemataTenant? persisted = tenant;
        var activeHosts = new Dictionary<string, SchemataTenantHost>(StringComparer.Ordinal) {
            ["acme.test"] = new() { Parent = tenant.CanonicalName, Host = "acme.test" },
        };

        var tenants = new Mock<IRepository<SchemataTenant>>();
        tenants.Setup(value => value.SingleOrDefaultAsync(
                          It.IsAny<Func<IQueryable<SchemataTenant>, IQueryable<SchemataTenant>>>(),
                          It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
               .Returns((Func<IQueryable<SchemataTenant>, IQueryable<SchemataTenant>> query, CancellationToken _, QueryOptions _) =>
                   ValueTask.FromResult(persisted is null ? null : query(new[] { persisted }.AsQueryable()).SingleOrDefault()));
        var hosts = new Mock<IRepository<SchemataTenantHost>>();
        hosts.Setup(value => value.SingleOrDefaultAsync(
                        It.IsAny<Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>>>(),
                        It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
             .Returns((Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>> query, CancellationToken _, QueryOptions _) =>
                 ValueTask.FromResult(query(activeHosts.Values.AsQueryable()).SingleOrDefault()));
        hosts.Setup(value => value.ListAsync(
                        It.IsAny<Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>>>(),
                        It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
             .Returns((Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>> query, CancellationToken _, QueryOptions _) =>
                 ToAsync(query(activeHosts.Values.AsQueryable()).ToArray()));

        var cache          = new Mock<ITenantProviderCache>();
        var tenantMutation = Mutation<SchemataTenant>();
        var hostMutation   = Mutation<SchemataTenantHost>();
        var failingUnit    = CommittingUnit();
        failingUnit.Setup(u => u.CommitAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("commit failed"));
        var passingUnit = CommittingUnit();
        var usePassing  = false;
        tenants.Setup(value => value.Begin()).Returns(() => usePassing ? passingUnit.Object : failingUnit.Object);

        using var provider = CreateProvider(tenants, hosts, cache, tenantMutation, hostMutation, services =>
            services.Configure<SchemataTenancyOptions>(o => o.SnapshotCacheExpiration = TimeSpan.FromSeconds(30)));

        // Warm both host and ID snapshots.
        await using (var warm = provider.CreateAsyncScope()) {
            var manager = warm.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
            Assert.Equal("before", (await manager.FindByHost("acme.test", CancellationToken.None))!.DisplayName);
            Assert.Equal("before", (await manager.FindByTenantId(tenant.Uid, CancellationToken.None))!.DisplayName);
        }

        // Failed commit must NOT invalidate snapshots.
        await using (var failScope = provider.CreateAsyncScope()) {
            var failedCopy = new SchemataTenant { Uid = tenant.Uid, Name = tenant.Name, CanonicalName = tenant.CanonicalName, DisplayName = tenant.DisplayName };
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                failScope.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>().SetDisplayNameAsync(failedCopy, "Fail", CancellationToken.None).AsTask());
        }
        await using (var stillCached = provider.CreateAsyncScope()) {
            var manager = stillCached.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
            Assert.Equal("before", (await manager.FindByHost("acme.test", CancellationToken.None))!.DisplayName);
            Assert.Equal("before", (await manager.FindByTenantId(tenant.Uid, CancellationToken.None))!.DisplayName);
        }

        // Committed update: even if provider cache RemoveAsync throws, snapshot invalidation still took effect.
        usePassing = true;
        cache.Setup(c => c.RemoveAsync(tenant.Uid.ToString())).ThrowsAsync(new InvalidOperationException("provider cleanup boom"));
        persisted = new SchemataTenant { Uid = tenant.Uid, Name = tenant.Name, CanonicalName = tenant.CanonicalName, DisplayName = "updated" };
        await using (var updateScope = provider.CreateAsyncScope()) {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                updateScope.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>().UpdateAsync(persisted, CancellationToken.None).AsTask());
        }
        await using (var afterUpdate = provider.CreateAsyncScope()) {
            var manager = afterUpdate.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
            Assert.Equal("updated", (await manager.FindByHost("acme.test", CancellationToken.None))!.DisplayName);
            Assert.Equal("updated", (await manager.FindByTenantId(tenant.Uid, CancellationToken.None))!.DisplayName);
        }

        // SetHosts reassigns acme.test -> beta.test: old host returns null, new host resolves updated tenant.
        cache.Reset();
        activeHosts.Clear();
        activeHosts["beta.test"] = new() { Parent = tenant.CanonicalName, Host = "beta.test" };
        passingUnit = CommittingUnit();
        await using (var hostScope = provider.CreateAsyncScope()) {
            await hostScope.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>()
                .SetHostsAsync(persisted, ["beta.test"], CancellationToken.None);
        }
        await using (var afterHosts = provider.CreateAsyncScope()) {
            var manager = afterHosts.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
            Assert.Null(await manager.FindByHost("acme.test", CancellationToken.None));
            Assert.Equal("updated", (await manager.FindByHost("beta.test", CancellationToken.None))!.DisplayName);
        }

        // Delete with host removal still invalidates host even if tenant deletion returns NoWrite; full delete yields null.
        tenantMutation.Setup(m => m.DeleteAsync(persisted, It.IsAny<IUnitOfWork?>(), It.IsAny<Operations>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MutationResult.NoWrite);
        hostMutation.Setup(m => m.DeleteAsync(It.IsAny<SchemataTenantHost>(), It.IsAny<IUnitOfWork?>(), It.IsAny<Operations>(), It.IsAny<CancellationToken>()))
            .Callback((SchemataTenantHost row, IUnitOfWork? _, Operations _, CancellationToken _) => activeHosts.Remove(row.Host!))
            .ReturnsAsync(MutationResult.Applied);
        passingUnit = CommittingUnit();
        await using (var hostOnlyDelete = provider.CreateAsyncScope()) {
            await hostOnlyDelete.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>()
                .DeleteAsync(persisted, CancellationToken.None);
        }
        await using (var afterHostDelete = provider.CreateAsyncScope()) {
            Assert.Null(await afterHostDelete.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>().FindByHost("beta.test", CancellationToken.None));
        }

        tenantMutation.Setup(m => m.DeleteAsync(persisted, It.IsAny<IUnitOfWork?>(), It.IsAny<Operations>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MutationResult.Applied);
        persisted   = null;
        passingUnit = CommittingUnit();
        await using (var fullDelete = provider.CreateAsyncScope()) {
            await fullDelete.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>()
                .DeleteAsync(tenant, CancellationToken.None);
        }
        await using (var afterDelete = provider.CreateAsyncScope()) {
            var manager = afterDelete.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
            Assert.Null(await manager.FindByHost("beta.test", CancellationToken.None));
            Assert.Null(await manager.FindByTenantId(tenant.Uid, CancellationToken.None));
        }
    }

    [Fact]
    public async Task Cached_Custom_Tenant_Subclass_DeepClones_Arbitrary_Mutable_Collections() {
        var tagA = Guid.NewGuid();
        var tagB = Guid.NewGuid();
        var persisted = new DerivedTenant {
            Uid           = Guid.NewGuid(),
            Name          = "derived",
            CanonicalName = "tenants/derived",
            DisplayName   = "Derived",
            Tags          = [tagA],
            Quotas        = new() { ["max"] = 10 },
            Features      = ["core"],
        };

        var tenants = new Mock<IRepository<DerivedTenant>>();
        tenants.Setup(value => value.SingleOrDefaultAsync(
                          It.IsAny<Func<IQueryable<DerivedTenant>, IQueryable<DerivedTenant>>>(),
                          It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
               .ReturnsAsync(persisted);
        var hosts = new Mock<IRepository<SchemataTenantHost>>();
        hosts.Setup(value => value.SingleOrDefaultAsync(
                        It.IsAny<Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>>>(),
                        It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
             .ReturnsAsync(new SchemataTenantHost { Parent = persisted.CanonicalName, Host = "derived.test" });

        var services = new ServiceCollection();
        services.AddSingleton(tenants.Object);
        services.AddSingleton(hosts.Object);
        services.AddSingleton(new Mock<ITenantProviderCache>().Object);
        services.AddSingleton(Mutation<DerivedTenant>().Object);
        services.AddSingleton(Mutation<SchemataTenantHost>().Object);
        new Schemata.Tenancy.Foundation.Features.SchemataTenancyFeature<
            Schemata.Tenancy.Foundation.Services.SchemataTenantManager<DerivedTenant, SchemataTenantHost>,
            DerivedTenant,
            SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), null!);
        services.Configure<SchemataTenancyOptions>(o => o.SnapshotCacheExpiration = TimeSpan.FromSeconds(30));

        await using var provider = services.BuildServiceProvider();
        DerivedTenant first;
        await using (var s1 = provider.CreateAsyncScope()) {
            first = (await s1.ServiceProvider.GetRequiredService<ITenantManager<DerivedTenant>>().FindByHost("derived.test", CancellationToken.None))!;
        }

        // Mutate arbitrary mutable collections on the returned derived instance.
        first.Tags.Add(tagB);
        first.Quotas["max"] = 999;
        first.Features.Add("tampered");

        await using (var s2 = provider.CreateAsyncScope()) {
            var manager = s2.ServiceProvider.GetRequiredService<ITenantManager<DerivedTenant>>();
            var byId    = (await manager.FindByTenantId(persisted.Uid, CancellationToken.None))!;
            var byHost  = (await manager.FindByHost("derived.test", CancellationToken.None))!;

            Assert.NotSame(first, byId);
            Assert.NotSame(byId, byHost);
            Assert.Equal([tagA], byId.Tags);
            Assert.Equal(10, byId.Quotas["max"]);
            Assert.Equal(["core"], byId.Features);
            Assert.Equal([tagA], byHost.Tags);
            Assert.Equal(10, byHost.Quotas["max"]);
            Assert.Equal(["core"], byHost.Features);
        }
    }

    [Fact]
    public async Task Cached_Derived_Tenant_DeepClones_Mutable_Struct_Holding_List() {
        var persisted = new RichDerivedTenant {
            Uid           = Guid.NewGuid(),
            Name          = "struct-tenant",
            CanonicalName = "tenants/struct-tenant",
            Bucket        = new() { Items = ["init"] },
        };

        await using var provider = BuildTypedProvider(persisted, "struct.test");
        RichDerivedTenant first;
        await using (var s1 = provider.CreateAsyncScope()) {
            first = (await s1.ServiceProvider.GetRequiredService<ITenantManager<RichDerivedTenant>>().FindByHost("struct.test", CancellationToken.None))!;
        }

        first.Bucket.Items.Add("tampered");

        await using (var s2 = provider.CreateAsyncScope()) {
            var second = (await s2.ServiceProvider.GetRequiredService<ITenantManager<RichDerivedTenant>>().FindByTenantId(persisted.Uid, CancellationToken.None))!;
            Assert.NotSame(first.Bucket.Items, second.Bucket.Items);
            Assert.Equal(["init"], second.Bucket.Items);
        }
    }

    [Fact]
    public async Task Cached_Derived_Tenant_Implementing_Shallow_ICloneable_Does_Not_Leak_DisplayNames() {
        var persisted = new CloneableDerivedTenant {
            Uid           = Guid.NewGuid(),
            Name          = "cloneable-tenant",
            CanonicalName = "tenants/cloneable-tenant",
            DisplayNames  = new() { ["en"] = "Original" },
        };

        await using var provider = BuildTypedProvider(persisted, "cloneable.test");
        CloneableDerivedTenant first;
        await using (var s1 = provider.CreateAsyncScope()) {
            first = (await s1.ServiceProvider.GetRequiredService<ITenantManager<CloneableDerivedTenant>>().FindByHost("cloneable.test", CancellationToken.None))!;
        }

        first.DisplayNames!["en"] = "Tampered";

        await using (var s2 = provider.CreateAsyncScope()) {
            var second = (await s2.ServiceProvider.GetRequiredService<ITenantManager<CloneableDerivedTenant>>().FindByTenantId(persisted.Uid, CancellationToken.None))!;
            Assert.NotSame(first.DisplayNames, second.DisplayNames);
            Assert.Equal("Original", second.DisplayNames!["en"]);
        }
    }

    [Fact]
    public async Task Cached_Tenant_With_ReadOnlyCollection_Hosts_DeepClones_Hosts_Without_Exception() {
        var persisted = new SchemataTenant {
            Uid           = Guid.NewGuid(),
            Name          = "ro-hosts",
            CanonicalName = "tenants/ro-hosts",
            Hosts = new List<SchemataTenantHost> {
                new() { Parent = "tenants/ro-hosts", Host = "ro.test" },
            }.AsReadOnly(),
        };

        await using var provider = BuildTypedProvider(persisted, "ro.test");
        SchemataTenant first;
        await using (var s1 = provider.CreateAsyncScope()) {
            first = (await s1.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>().FindByHost("ro.test", CancellationToken.None))!;
        }

        var firstHosts = Assert.IsType<ReadOnlyCollection<SchemataTenantHost>>(first.Hosts);
        firstHosts[0].Host = "tampered.test";

        await using (var s2 = provider.CreateAsyncScope()) {
            var second      = (await s2.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>().FindByTenantId(persisted.Uid, CancellationToken.None))!;
            var secondHosts = Assert.IsType<ReadOnlyCollection<SchemataTenantHost>>(second.Hosts);
            Assert.NotSame(firstHosts, secondHosts);
            Assert.NotSame(firstHosts[0], secondHosts[0]);
            Assert.Equal("ro.test", secondHosts[0].Host);
        }
    }

    [Fact]
    public async Task Cached_Derived_Tenant_DeepClones_Nested_Settings_With_GetterOnly_List_And_Public_Field() {
        var persisted = new RichDerivedTenant {
            Uid           = Guid.NewGuid(),
            Name          = "nested-settings",
            CanonicalName = "tenants/nested-settings",
            Settings      = new() { MaxSeats = 25 },
        };
        persisted.Settings.AllowedOrigins.Add("https://app.example.test");

        await using var provider = BuildTypedProvider(persisted, "settings.test");
        RichDerivedTenant first;
        await using (var s1 = provider.CreateAsyncScope()) {
            first = (await s1.ServiceProvider.GetRequiredService<ITenantManager<RichDerivedTenant>>().FindByHost("settings.test", CancellationToken.None))!;
        }

        first.Settings.AllowedOrigins.Add("https://evil.test");
        first.Settings.MaxSeats = 999;

        await using (var s2 = provider.CreateAsyncScope()) {
            var second = (await s2.ServiceProvider.GetRequiredService<ITenantManager<RichDerivedTenant>>().FindByTenantId(persisted.Uid, CancellationToken.None))!;
            Assert.NotSame(first.Settings, second.Settings);
            Assert.NotSame(first.Settings.AllowedOrigins, second.Settings.AllowedOrigins);
            Assert.Equal(["https://app.example.test"], second.Settings.AllowedOrigins);
            Assert.Equal(25, second.Settings.MaxSeats);
        }
    }

    [Fact]
    public async Task Update_TenantA_Invalidates_TenantA_While_TenantB_Remains_Cached() {
        var tenantA = new SchemataTenant { Uid = Guid.NewGuid(), Name = "alpha", CanonicalName = "tenants/alpha", DisplayName = "Alpha v1" };
        var tenantB = new SchemataTenant { Uid = Guid.NewGuid(), Name = "beta", CanonicalName = "tenants/beta", DisplayName = "Beta v1" };

        var queriesA = 0;
        var queriesB = 0;

        var tenants = new Mock<IRepository<SchemataTenant>>();
        var unit    = CommittingUnit(() => { });
        tenants.Setup(value => value.Begin()).Returns(unit.Object);
        tenants.Setup(value => value.SingleOrDefaultAsync(
                          It.IsAny<Func<IQueryable<SchemataTenant>, IQueryable<SchemataTenant>>>(),
                          It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
               .ReturnsAsync((
                   Func<IQueryable<SchemataTenant>, IQueryable<SchemataTenant>> predicate,
                   CancellationToken                                           _,
                   QueryOptions                                                _
               ) => {
                   var matches = predicate(new[] { tenantA, tenantB }.AsQueryable()).ToList();
                   var hit     = matches.SingleOrDefault();
                   if (hit?.Uid == tenantA.Uid) {
                       queriesA++;
                   } else if (hit?.Uid == tenantB.Uid) {
                       queriesB++;
                   }

                   return hit;
               });

        var hosts = new Mock<IRepository<SchemataTenantHost>>();
        hosts.Setup(value => value.SingleOrDefaultAsync(
                        It.IsAny<Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>>>(),
                        It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
             .ReturnsAsync((
                 Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>> predicate,
                 CancellationToken                                                   _,
                 QueryOptions                                                        _
             ) => predicate(new[] {
                 new SchemataTenantHost { Parent = tenantA.CanonicalName, Host = "alpha.test" },
                 new SchemataTenantHost { Parent = tenantB.CanonicalName, Host = "beta.test" },
             }.AsQueryable()).SingleOrDefault());

        var services = new ServiceCollection();
        services.AddSingleton(tenants.Object);
        services.AddSingleton(hosts.Object);
        services.AddSingleton(new Mock<ITenantProviderCache>().Object);
        services.AddSingleton(Mutation<SchemataTenant>().Object);
        services.AddSingleton(Mutation<SchemataTenantHost>().Object);
        new Schemata.Tenancy.Foundation.Features.SchemataTenancyFeature<
            Schemata.Tenancy.Foundation.Services.SchemataTenantManager<SchemataTenant, SchemataTenantHost>,
            SchemataTenant,
            SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), null!);
        services.Configure<SchemataTenancyOptions>(o => o.SnapshotCacheExpiration = TimeSpan.FromSeconds(30));

        await using var provider = services.BuildServiceProvider();

        // Warm both Tenant A and Tenant B (both by host and id).
        await using (var scope = provider.CreateAsyncScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
            Assert.Equal("Alpha v1", (await manager.FindByHost("alpha.test", CancellationToken.None))?.DisplayName);
            Assert.Equal("Beta v1", (await manager.FindByHost("beta.test", CancellationToken.None))?.DisplayName);
        }

        Assert.Equal(1, queriesA);
        Assert.Equal(1, queriesB);

        // Mutate Tenant A only.
        tenantA.DisplayName = "Alpha v2";
        await using (var updateScope = provider.CreateAsyncScope()) {
            await updateScope.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>()
                             .UpdateAsync(tenantA, CancellationToken.None);
        }

        // Tenant A must miss and re-query DB; Tenant B must stay cached with 0 extra DB queries.
        await using (var verifyScope = provider.CreateAsyncScope()) {
            var manager = verifyScope.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
            Assert.Equal("Alpha v2", (await manager.FindByTenantId(tenantA.Uid, CancellationToken.None))?.DisplayName);
            Assert.Equal("Beta v1", (await manager.FindByHost("beta.test", CancellationToken.None))?.DisplayName);
            Assert.Equal("Beta v1", (await manager.FindByTenantId(tenantB.Uid, CancellationToken.None))?.DisplayName);
        }

        Assert.Equal(2, queriesA);
        Assert.Equal(1, queriesB);
    }

    private static ServiceProvider BuildTypedProvider<TTenant>(TTenant persisted, string host)
        where TTenant : SchemataTenant {
        var tenants = new Mock<IRepository<TTenant>>();
        tenants.Setup(value => value.SingleOrDefaultAsync(
                          It.IsAny<Func<IQueryable<TTenant>, IQueryable<TTenant>>>(),
                          It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
               .ReturnsAsync(persisted);
        var hosts = new Mock<IRepository<SchemataTenantHost>>();
        hosts.Setup(value => value.SingleOrDefaultAsync(
                        It.IsAny<Func<IQueryable<SchemataTenantHost>, IQueryable<SchemataTenantHost>>>(),
                        It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
             .ReturnsAsync(new SchemataTenantHost { Parent = persisted.CanonicalName, Host = host });

        var services = new ServiceCollection();
        services.AddSingleton(tenants.Object);
        services.AddSingleton(hosts.Object);
        services.AddSingleton(new Mock<ITenantProviderCache>().Object);
        services.AddSingleton(Mutation<TTenant>().Object);
        services.AddSingleton(Mutation<SchemataTenantHost>().Object);
        new Schemata.Tenancy.Foundation.Features.SchemataTenancyFeature<
            Schemata.Tenancy.Foundation.Services.SchemataTenantManager<TTenant, SchemataTenantHost>,
            TTenant,
            SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), null!);
        services.Configure<SchemataTenancyOptions>(o => o.SnapshotCacheExpiration = TimeSpan.FromSeconds(30));

        return services.BuildServiceProvider();
    }

    public sealed class DerivedTenant : SchemataTenant
    {
        public List<Guid> Tags { get; set; } = [];
        public Dictionary<string, int> Quotas { get; set; } = [];
        public HashSet<string> Features { get; set; } = [];
    }

    public struct MutableBucket
    {
        public List<string> Items;
    }

    public sealed class NestedSettings
    {
        public List<string> AllowedOrigins { get; } = [];
        public int MaxSeats;
    }

    public sealed class RichDerivedTenant : SchemataTenant
    {
        public MutableBucket  Bucket   { get; set; }
        public NestedSettings Settings { get; set; } = new();
    }

    [Fact]
    public async Task Cached_Derived_Tenant_Clones_Writable_CultureInfo_And_Preserves_ReadOnly_CultureInfo() {
        var persisted = new CultureDerivedTenant {
            Uid             = Guid.NewGuid(),
            Name            = "culture-tenant",
            CanonicalName   = "tenants/culture-tenant",
            Culture         = new CultureInfo("en-US"),
            WrappedCulture  = new() { Culture = new CultureInfo("en-US") },
            ReadOnlyCulture = CultureInfo.ReadOnly(new CultureInfo("fr-FR")),
        };
        var expectedSymbol = persisted.Culture.NumberFormat.CurrencySymbol;

        await using var provider = BuildTypedProvider(persisted, "culture.test");
        CultureDerivedTenant first;
        await using (var s1 = provider.CreateAsyncScope()) {
            first = (await s1.ServiceProvider.GetRequiredService<ITenantManager<CultureDerivedTenant>>().FindByHost("culture.test", CancellationToken.None))!;
        }

        first.Culture!.NumberFormat.CurrencySymbol = "XYZ";
        first.WrappedCulture.Culture!.NumberFormat.CurrencySymbol = "ABC";

        await using (var s2 = provider.CreateAsyncScope()) {
            var second = (await s2.ServiceProvider.GetRequiredService<ITenantManager<CultureDerivedTenant>>().FindByTenantId(persisted.Uid, CancellationToken.None))!;
            Assert.NotSame(first.Culture, second.Culture);
            Assert.NotSame(first.WrappedCulture.Culture, second.WrappedCulture.Culture);
            Assert.Equal(expectedSymbol, second.Culture!.NumberFormat.CurrencySymbol);
            Assert.Equal(expectedSymbol, second.WrappedCulture.Culture!.NumberFormat.CurrencySymbol);
            Assert.Same(persisted.ReadOnlyCulture, second.ReadOnlyCulture);

            second.Culture.NumberFormat.CurrencySymbol = "DEF";
            second.WrappedCulture.Culture.NumberFormat.CurrencySymbol = "GHI";
        }

        await using (var s3 = provider.CreateAsyncScope()) {
            var third = (await s3.ServiceProvider.GetRequiredService<ITenantManager<CultureDerivedTenant>>().FindByHost("culture.test", CancellationToken.None))!;
            Assert.Equal(expectedSymbol, third.Culture!.NumberFormat.CurrencySymbol);
            Assert.Equal(expectedSymbol, third.WrappedCulture.Culture!.NumberFormat.CurrencySymbol);
            Assert.Same(persisted.ReadOnlyCulture, third.ReadOnlyCulture);
        }
    }

    [Fact]
    public async Task Cached_Derived_Tenant_Handles_SelfReferential_ReadOnlyCollection_And_Preserves_ReadOnlyDictionary_Comparer() {
        var selfList = new List<object>();
        var roList   = selfList.AsReadOnly();
        selfList.Add(roList);

        var innerDict = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["Key"] = 42 };
        var selfDict  = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        var roSelfDict = new ReadOnlyDictionary<string, object>(selfDict);
        selfDict["Self"] = roSelfDict;

        var persisted = new ReadOnlyEdgeTenant {
            Uid           = Guid.NewGuid(),
            Name          = "ro-edge-tenant",
            CanonicalName = "tenants/ro-edge-tenant",
            SelfRefList   = roList,
            CaseMap       = new(innerDict),
            NestedCaseMap = new(new ReadOnlyDictionary<string, int>(innerDict)),
            SelfRefDict   = roSelfDict,
        };

        await using var provider = BuildTypedProvider(persisted, "ro-edge.test");
        ReadOnlyEdgeTenant first;
        await using (var s1 = provider.CreateAsyncScope()) {
            first = (await s1.ServiceProvider.GetRequiredService<ITenantManager<ReadOnlyEdgeTenant>>().FindByHost("ro-edge.test", CancellationToken.None))!;
        }

        await using (var s2 = provider.CreateAsyncScope()) {
            var second = (await s2.ServiceProvider.GetRequiredService<ITenantManager<ReadOnlyEdgeTenant>>().FindByTenantId(persisted.Uid, CancellationToken.None))!;
            Assert.NotSame(first.SelfRefList, second.SelfRefList);
            Assert.Same(second.SelfRefList, second.SelfRefList[0]);
            Assert.True(second.CaseMap.TryGetValue("key", out var val));
            Assert.Equal(42, val);
            Assert.True(second.NestedCaseMap.TryGetValue("key", out var nestedVal));
            Assert.Equal(42, nestedVal);
            Assert.NotSame(first.SelfRefDict, second.SelfRefDict);
            Assert.Same(second.SelfRefDict, second.SelfRefDict["self"]);
        }
    }

    public sealed class CloneableDerivedTenant : SchemataTenant, ICloneable
    {
        public object Clone() => MemberwiseClone();
    }

    public struct CultureBucket
    {
        public CultureInfo? Culture;
    }

    public sealed class CultureDerivedTenant : SchemataTenant
    {
        public CultureInfo?  Culture         { get; set; }
        public CultureBucket WrappedCulture  { get; set; }
        public CultureInfo?  ReadOnlyCulture { get; set; }
    }

    public sealed class ReadOnlyEdgeTenant : SchemataTenant
    {
        public ReadOnlyCollection<object>          SelfRefList   { get; set; } = new([]);
        public ReadOnlyDictionary<string, int>     CaseMap       { get; set; } = new(new Dictionary<string, int>());
        public ReadOnlyDictionary<string, int>     NestedCaseMap { get; set; } = new(new Dictionary<string, int>());
        public ReadOnlyDictionary<string, object>  SelfRefDict   { get; set; } = new(new Dictionary<string, object>());
    }

    private static SchemataTenant Tenant(string name) {
        return new() { Uid = Guid.NewGuid(), Name = name, CanonicalName = "tenants/" + name };
    }

    private static async IAsyncEnumerable<T> ToAsync<T>(IEnumerable<T> rows) {
        foreach (var row in rows) {
            yield return row;
        }

        await Task.CompletedTask;
    }
}
