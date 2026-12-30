using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Xunit;

namespace Schemata.Entity.Repository.Tests;

public sealed class OriginalProjectionShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reject_Entity_Boxed_Scalar_And_Method_Projections_Before_Lookup(bool hasStagedOriginal) {
        var repository = new Mock<IRepository<Row>>(MockBehavior.Strict);
        var source = hasStagedOriginal ? repository.As<IOriginalStateSource<Row>>() : null;
        var reader = new DefaultOriginalStateReader<Row>();
        var entity = new Row { Uid = Guid.Parse("00000000-0000-0000-0000-000000000001") };

        var whole = await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadOriginalAsync(repository.Object, entity, value => value).AsTask());
        var boxed = await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadOriginalAsync(repository.Object, entity, value => (object?)value.TenantUid).AsTask());
        var method = await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadOriginalAsync(repository.Object, entity, value => value.Uid.ToString()).AsTask());

        Assert.Equal("projection", whole.ParamName);
        Assert.Equal("projection", boxed.ParamName);
        Assert.Equal("projection", method.ParamName);
        repository.VerifyNoOtherCalls();

        var snapshot = new Row { Uid = entity.Uid, TenantUid = Guid.Parse("00000000-0000-0000-0000-000000000002") };
        if (source is not null) {
            source.Setup(value => value.TryReadOriginalAsync(entity, It.IsAny<Expression<Func<Row, Guid?>>>(), default, default))
                .Returns((Row _, Expression<Func<Row, Guid?>> projection, CancellationToken _, QueryOptions _) =>
                    ValueTask.FromResult((true, new OriginalResult<Guid?>(true, projection.Compile()(snapshot)))));
        } else {
            var other = new Row { Uid = Guid.Parse("00000000-0000-0000-0000-000000000003"), TenantUid = null };
            repository.Setup(repo => repo.SingleOrDefaultAsync(
                It.IsAny<Func<IQueryable<Row>, IQueryable<OriginalResult<Guid?>>>>(), default, default))
                .Returns((Func<IQueryable<Row>, IQueryable<OriginalResult<Guid?>>> query, CancellationToken _, QueryOptions _) =>
                    ValueTask.FromResult(query(new[] { other, snapshot }.AsQueryable()).SingleOrDefault()));
        }

        var original = await reader.ReadOriginalAsync(repository.Object, entity, value => value.TenantUid);
        Assert.True(original.Found);
        Assert.Equal(snapshot.TenantUid, original.Value);
    }

    [Schemata.Abstractions.Entities.PrimaryKey(nameof(Uid))]
    public sealed class Row
    {
        public Guid Uid { get; set; }
        public Guid? TenantUid { get; set; }
    }
}
