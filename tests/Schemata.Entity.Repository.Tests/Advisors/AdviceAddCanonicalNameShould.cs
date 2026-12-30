using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.Repository.Advisors;
using Schemata.Entity.Repository.Tests.Fixtures;
using Xunit;

namespace Schemata.Entity.Repository.Tests.Advisors;

public class AdviceAddCanonicalNameShould
{
    [Fact]
    public async Task Advise_EntityWithCanonicalNameAndPattern_SetsCanonicalName() {
        var advisor    = new AdviceAddCanonicalName<Student>();
        var ctx        = new AdviceContext(Mock.Of<IServiceProvider>(MockBehavior.Strict));
        var repository = new Mock<IRepository<Student>>().Object;
        var entity     = new Student { Name = "alice" };

        var result = await advisor.AdviseAsync(ctx, repository, entity, default, CancellationToken.None);

        Assert.Equal(AdviseResult.Continue, result);
        Assert.Equal("students/alice", entity.CanonicalName);
    }

    [Fact]
    public async Task Advise_EntityWithoutCanonicalNameInterface_Continues() {
        var advisor    = new AdviceAddCanonicalName<PlainEntity>();
        var ctx        = new AdviceContext(Mock.Of<IServiceProvider>(MockBehavior.Strict));
        var repository = new Mock<IRepository<PlainEntity>>().Object;
        var entity     = new PlainEntity();

        var result = await advisor.AdviseAsync(ctx, repository, entity, default, CancellationToken.None);

        Assert.Equal(AdviseResult.Continue, result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("custom/test")]
    public async Task Advise_EntityWithNoPattern_LeavesCanonicalNameUnchanged(string? canonicalName) {
        var advisor    = new AdviceAddCanonicalName<NoPatternEntity>();
        var ctx        = new AdviceContext(Mock.Of<IServiceProvider>(MockBehavior.Strict));
        var repository = new Mock<IRepository<NoPatternEntity>>().Object;
        var entity     = new NoPatternEntity { Name = "test", CanonicalName = canonicalName };

        var result = await advisor.AdviseAsync(ctx, repository, entity, default, CancellationToken.None);

        Assert.Equal(AdviseResult.Continue, result);
        Assert.Equal(canonicalName, entity.CanonicalName);
    }
}
