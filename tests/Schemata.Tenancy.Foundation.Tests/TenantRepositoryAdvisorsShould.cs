using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Tenancy.Foundation.Repository;
using Xunit;
using PrimaryKeyAttribute = Schemata.Abstractions.Entities.PrimaryKeyAttribute;

namespace Schemata.Tenancy.Foundation.Tests;

[Trait("Layer", "Unit")]
public sealed class TenantRepositoryAdvisorsShould
{
    private static readonly Guid TenantUid = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherUid  = Guid.Parse("00000000-0000-0000-0000-000000000002");

    [Fact]
    public async Task Stamp_The_Bound_Identity_Regardless_Of_The_Ambient_Tenant() {
        var provider = BindingProvider(TenantUid);
        var advisor        = new AdviceAddTenant<Row>();
        var row            = new Row { TenantUid = OtherUid };

        Assert.Equal(AdviseResult.Continue,
            await advisor.AdviseAsync(new(provider), new Mock<IRepository<Row>>().Object, row, default));
        Assert.Equal(TenantUid, row.TenantUid);
    }

    [Fact]
    public async Task Filter_Queries_By_The_Bound_Identity() {
        var provider = BindingProvider(TenantUid);
        var rows = new List<Row> {
            new() { Uid = Guid.NewGuid(), TenantUid = TenantUid },
            new() { Uid = Guid.NewGuid(), TenantUid = OtherUid },
            new() { Uid = Guid.NewGuid() },
        };
        var container = new QueryContainer<Row>(new Mock<IRepository<Row>>().Object, rows.AsQueryable());

        Assert.Equal(AdviseResult.Continue,
            await new AdviceBuildQueryTenant<Row>().AdviseAsync(new(provider), container));
        Assert.Equal(TenantUid, Assert.Single(container.Query).TenantUid);
    }

    [Fact]
    public async Task Build_Independent_Filters_For_Two_Tenant_Bindings() {
        var providerA = BindingProvider(TenantUid);
        var providerB = BindingProvider(OtherUid);
        var rows = new List<Row> {
            new() { Uid = Guid.NewGuid(), TenantUid = TenantUid },
            new() { Uid = Guid.NewGuid(), TenantUid = OtherUid },
        };
        var containerA = new QueryContainer<Row>(new Mock<IRepository<Row>>().Object, rows.AsQueryable());
        var containerB = new QueryContainer<Row>(new Mock<IRepository<Row>>().Object, rows.AsQueryable());

        await new AdviceBuildQueryTenant<Row>().AdviseAsync(new(providerA), containerA);
        await new AdviceBuildQueryTenant<Row>().AdviseAsync(new(providerB), containerB);

        Assert.Equal(TenantUid, Assert.Single(containerA.Query).TenantUid);
        Assert.Equal(OtherUid, Assert.Single(containerB.Query).TenantUid);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reject_Cross_Tenant_Mutation_Through_The_Advisor(bool remove) {
        var repository = new Mock<IRepository<Row>>();
        var reader     = new Mock<IOriginalStateReader<Row>>();
        reader.Setup(value => value.ReadOriginalAsync(
                repository.Object,
                It.IsAny<Row>(),
                It.IsAny<System.Linq.Expressions.Expression<Func<Row, Guid?>>>(),
                It.IsAny<System.Threading.CancellationToken>(),
                It.IsAny<QueryOptions>()))
            .ReturnsAsync(new OriginalResult<Guid?>(true, OtherUid));
        var provider = BindingProvider(TenantUid, reader.Object);
        var row = new Row { TenantUid = OtherUid };

        await Assert.ThrowsAsync<PermissionDeniedException>(() => remove
            ? new AdviceRemoveTenant<Row>().AdviseAsync(new(provider), repository.Object, row, default)
            : new AdviceUpdateTenant<Row>().AdviseAsync(new(provider), repository.Object, row, default));
        Assert.Equal(OtherUid, row.TenantUid);
    }

    [Fact]
    public async Task Ignore_Entities_Without_The_Tenant_Trait() {
        var provider = Mock.Of<IServiceProvider>();
        var repository     = new Mock<IRepository<Plain>>().Object;
        var row            = new Plain();
        var container      = new QueryContainer<Plain>(repository, new List<Plain> { row, new() }.AsQueryable());

        Assert.Equal(AdviseResult.Continue, await new AdviceAddTenant<Plain>().AdviseAsync(new(provider), repository, row, default));
        Assert.Equal(AdviseResult.Continue, await new AdviceBuildQueryTenant<Plain>().AdviseAsync(new(provider), container));
        Assert.Equal(AdviseResult.Continue, await new AdviceUpdateTenant<Plain>().AdviseAsync(new(provider), repository, row, default));
        Assert.Equal(AdviseResult.Continue, await new AdviceRemoveTenant<Plain>().AdviseAsync(new(provider), repository, row, default));
        Assert.Equal(2, container.Query.Count());
    }

    private static IServiceProvider BindingProvider(Guid uid, IOriginalStateReader<Row>? reader = null) {
        var provider = new Mock<IServiceProvider>();
        provider.Setup(value => value.GetService(typeof(TenantRepositoryBinding))).Returns(new TenantRepositoryBinding(uid));
        provider.Setup(value => value.GetService(typeof(IOriginalStateReader<Row>))).Returns(reader);
        return provider.Object;
    }

    [PrimaryKey(nameof(Uid))]
    public sealed class Row : ITenant, IIdentifier, IConcurrency
    {
        public Guid? TenantUid { get; set; }
        public Guid Uid { get; set; }
        [ConcurrencyCheck]
        public Guid Timestamp { get; set; }
    }

    public sealed class Plain
    {
        public Guid Uid { get; set; }
    }
}
