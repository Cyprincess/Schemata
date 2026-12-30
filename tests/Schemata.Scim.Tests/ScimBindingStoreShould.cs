using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Entity.Repository;
using Schemata.Scim.Entities;
using Schemata.Scim.Models;
using Schemata.Scim.Services;
using Xunit;

namespace Schemata.Scim.Tests;

[Trait("Layer", "Unit")]
public sealed class ScimBindingStoreShould
{
    [Fact]
    public async Task Reads_Use_Resource_Domain_And_External_Or_Entity_Identity() {
        var expected = new ScimProvisioningBinding { ResourceType = "User", ProvisioningDomain = "domain-a", ExternalId = "external-1", EntityUid = Guid.NewGuid() };
        var rows = new[] {
            expected,
            new ScimProvisioningBinding { ResourceType = "User", ProvisioningDomain = "domain-b", ExternalId = "external-1", EntityUid = Guid.NewGuid() },
            new ScimProvisioningBinding { ResourceType = "User", ProvisioningDomain = "domain-a", ExternalId = "external-2", EntityUid = Guid.NewGuid() },
            new ScimProvisioningBinding { ResourceType = "Group", ProvisioningDomain = "domain-a", ExternalId = "external-1", EntityUid = expected.EntityUid },
        };
        var repository = new Mock<IRepository<ScimProvisioningBinding>>();
        repository.Setup(item => item.SingleOrDefaultAsync(
                It.IsAny<Func<IQueryable<ScimProvisioningBinding>, IQueryable<ScimProvisioningBinding>>>(),
                It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .Returns((Func<IQueryable<ScimProvisioningBinding>, IQueryable<ScimProvisioningBinding>> predicate, CancellationToken _, QueryOptions _) =>
                new ValueTask<ScimProvisioningBinding?>(predicate(rows.AsQueryable()).SingleOrDefault()));
        var services = new Mock<IServiceProvider>(MockBehavior.Strict);
        services.Setup(provider => provider.GetService(typeof(IRepository<ScimProvisioningBinding>))).Returns(repository.Object);
        var store = new ScimBindingStore(services.Object);

        Assert.Equal(expected.EntityUid, (await store.FindByExternalIdAsync("User", "domain-a", "external-1", CancellationToken.None))?.EntityUid);
        var byUid = await store.FindByEntityUidAsync("User", expected.EntityUid, "domain-a", CancellationToken.None);
        Assert.NotNull(byUid);
        Assert.Equal(expected.EntityUid, byUid.EntityUid);
        Assert.Equal("domain-a", byUid.ProvisioningDomain);
        Assert.Equal("external-1", byUid.ExternalId);
        Assert.Null(await store.FindByEntityUidAsync("User", expected.EntityUid, "domain-b", CancellationToken.None));
        Assert.Null(await store.FindByExternalIdAsync("User", "domain-c", "external-1", CancellationToken.None));
    }

    [Fact]
    public async Task Writes_Join_The_Caller_Transaction_Without_Committing() {
        var repository = new Mock<IRepository<ScimProvisioningBinding>>(MockBehavior.Strict);
        var transaction = new Mock<IUnitOfWork>(MockBehavior.Strict);
        var binding = new ScimProvisioningBinding { ResourceType = "User", ProvisioningDomain = "domain-a", ExternalId = "external-1", EntityUid = Guid.NewGuid() };
        repository.Setup(item => item.Join(transaction.Object));
        repository.Setup(item => item.AddAsync(binding, It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>())).ReturnsAsync(MutationResult.Applied);
        repository.Setup(item => item.RemoveAsync(binding, It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>())).ReturnsAsync(MutationResult.Applied);
        var services = new Mock<IServiceProvider>(MockBehavior.Strict);
        services.Setup(provider => provider.GetService(typeof(IRepository<ScimProvisioningBinding>))).Returns(repository.Object);
        var store = new ScimBindingStore(services.Object);

        await store.StageAsync(binding, transaction.Object, CancellationToken.None);
        await store.RemoveAsync(binding, transaction.Object, CancellationToken.None);

        repository.Verify(item => item.Join(transaction.Object), Times.Exactly(2));
        repository.Verify(item => item.AddAsync(binding, It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Once);
        repository.Verify(item => item.RemoveAsync(binding, It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Once);
        transaction.Verify(item => item.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Batch_Reads_Load_Domain_And_Entity_Sets_Without_N_Plus_One() {
        var uidA = Guid.NewGuid();
        var uidB = Guid.NewGuid();
        var bindingA = new ScimProvisioningBinding { ResourceType = "User", ProvisioningDomain = "domain-a", ExternalId = "ext-a", EntityUid = uidA };
        var bindingB = new ScimProvisioningBinding { ResourceType = "User", ProvisioningDomain = "domain-b", ExternalId = "ext-b", EntityUid = uidB };
        var rows = new[] {
            bindingA, bindingB,
            new ScimProvisioningBinding { ResourceType = "User", ProvisioningDomain = "domain-a", ExternalId = "ext-c", EntityUid = Guid.NewGuid() },
            new ScimProvisioningBinding { ResourceType = "Group", ProvisioningDomain = "domain-a", ExternalId = "ext-group", EntityUid = uidA },
        };
        var repository = new Mock<IRepository<ScimProvisioningBinding>>();
        repository.Setup(item => item.ListAsync(
                It.IsAny<Func<IQueryable<ScimProvisioningBinding>, IQueryable<ScimProvisioningBinding>>>(),
                It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .Returns((Func<IQueryable<ScimProvisioningBinding>, IQueryable<ScimProvisioningBinding>> predicate, CancellationToken _, QueryOptions _) =>
                AsAsyncEnumerable(predicate(rows.AsQueryable())));
        var services = new Mock<IServiceProvider>(MockBehavior.Strict);
        services.Setup(provider => provider.GetService(typeof(IRepository<ScimProvisioningBinding>))).Returns(repository.Object);
        var store = new ScimBindingStore(services.Object);

        var byDomain = await store.ListByDomainAsync("User", "domain-a", CancellationToken.None);
        Assert.Equal(new[] { "ext-a", "ext-c" }, byDomain.Values.Select(row => row.ExternalId).OrderBy(id => id));
        Assert.Equal("ext-a", byDomain[uidA].ExternalId);

        var byUidsInDomain = await store.ListByEntityUidsAsync("User", "domain-a", [uidA, uidB], CancellationToken.None);
        Assert.Single(byUidsInDomain);
        Assert.Equal("ext-a", byUidsInDomain[uidA].ExternalId);

        var byUidsAllDomains = await store.ListByEntityUidsAsync("User", [uidA, uidB], CancellationToken.None);
        Assert.Equal(new[] { "ext-a", "ext-b" }, byUidsAllDomains.Select(row => row.ExternalId).OrderBy(id => id));
        Assert.Empty(await store.ListByEntityUidsAsync("User", "domain-a", [], CancellationToken.None));
        Assert.Empty(await store.ListByEntityUidsAsync("User", [], CancellationToken.None));
        repository.Verify(item => item.ListAsync(
            It.IsAny<Func<IQueryable<ScimProvisioningBinding>, IQueryable<ScimProvisioningBinding>>>(),
            It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()), Times.Exactly(3));
    }

    [Fact]
    public async Task Transactional_Reads_And_Sync_Join_Caller_Transaction_And_Enforce_Uniqueness() {
        var uidA = Guid.NewGuid();
        var uidB = Guid.NewGuid();
        var existing = new ScimProvisioningBinding { ResourceType = "User", ProvisioningDomain = "domain-a", ExternalId = "ext-taken", EntityUid = uidA };
        var rows = new[] { existing };
        var repository = new Mock<IRepository<ScimProvisioningBinding>>(MockBehavior.Strict);
        var transaction = new Mock<IUnitOfWork>(MockBehavior.Strict);
        var joined = false;
        void RequireJoin() {
            Assert.True(joined);
            joined = false;
        }

        repository.Setup(item => item.Join(transaction.Object)).Callback(() => joined = true);
        repository.Setup(item => item.SingleOrDefaultAsync(
                It.IsAny<Func<IQueryable<ScimProvisioningBinding>, IQueryable<ScimProvisioningBinding>>>(),
                It.IsAny<CancellationToken>(), It.Is<QueryOptions>(options => options.IgnoreCache)))
            .Returns((Func<IQueryable<ScimProvisioningBinding>, IQueryable<ScimProvisioningBinding>> predicate, CancellationToken _, QueryOptions _) => {
                RequireJoin();
                return new ValueTask<ScimProvisioningBinding?>(predicate(rows.AsQueryable()).SingleOrDefault());
            });
        repository.Setup(item => item.AddAsync(It.IsAny<ScimProvisioningBinding>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()))
            .Callback(RequireJoin).ReturnsAsync(MutationResult.Applied);
        repository.Setup(item => item.UpdateAsync(existing, It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()))
            .Callback(RequireJoin).ReturnsAsync(MutationResult.Applied);
        var services = new Mock<IServiceProvider>(MockBehavior.Strict);
        services.Setup(provider => provider.GetService(typeof(IRepository<ScimProvisioningBinding>))).Returns(repository.Object);
        var store = new ScimBindingStore(services.Object);

        Assert.Same(existing, await store.FindByEntityUidAsync("User", uidA, "domain-a", transaction.Object, CancellationToken.None));
        await store.EnsureAvailableAsync("User", "domain-a", "ext-taken", uidA, transaction.Object, CancellationToken.None);
        var conflict = await Assert.ThrowsAsync<ScimProtocolException>(() =>
            store.EnsureAvailableAsync("User", "domain-a", "ext-taken", uidB, transaction.Object, CancellationToken.None));
        Assert.Equal(409, conflict.Status);
        Assert.Equal(ScimConstants.Uniqueness, conflict.ScimType);

        await store.SyncAsync("User", uidB, "domain-a", null, null, transaction.Object, CancellationToken.None);
        await store.SyncAsync("User", uidA, "domain-a", "ext-new", existing, transaction.Object, CancellationToken.None);
        Assert.Equal("ext-new", existing.ExternalId);
        await store.SyncAsync("User", uidA, "domain-a", null, existing, transaction.Object, CancellationToken.None);
        Assert.Null(existing.ExternalId);
        repository.Verify(item => item.AddAsync(
            It.Is<ScimProvisioningBinding>(b => b.ResourceType == "User" && b.EntityUid == uidB && b.ProvisioningDomain == "domain-a" && b.ExternalId == null),
            It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Once);
        repository.Verify(item => item.Join(transaction.Object), Times.Exactly(6));
        repository.Verify(item => item.UpdateAsync(existing, It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Exactly(2));
        repository.Verify(item => item.RemoveAsync(It.IsAny<ScimProvisioningBinding>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Never);
        transaction.Verify(item => item.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    private static async IAsyncEnumerable<T> AsAsyncEnumerable<T>(IEnumerable<T> items) {
        await Task.Yield();
        foreach (var item in items) {
            yield return item;
        }
    }
}
