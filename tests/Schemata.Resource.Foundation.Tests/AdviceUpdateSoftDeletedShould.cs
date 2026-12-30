using System;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Tests.Shared.Resources;
using Xunit;

namespace Schemata.Resource.Foundation.Tests;

public class AdviceUpdateSoftDeletedShould
{
    [Fact]
    public async Task SoftDeletedEntity_ThrowsFailedPrecondition() {
        var advisor = new AdviceUpdateSoftDeleted<TrashStudent, TrashStudent, TrashStudent>();
        var ctx     = new AdviceContext(Mock.Of<IServiceProvider>());
        var entity  = new TrashStudent { CanonicalName = "trashStudents/alice-1", DeleteTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };

        await Assert.ThrowsAsync<FailedPreconditionException>(() => advisor.AdviseAsync(ctx, new(), entity, null, new HandledResponse<UpdateResultBase<TrashStudent>>()));
    }

    [Fact]
    public async Task LiveEntity_Continues() {
        var advisor = new AdviceUpdateSoftDeleted<TrashStudent, TrashStudent, TrashStudent>();
        var ctx     = new AdviceContext(Mock.Of<IServiceProvider>());
        var entity  = new TrashStudent { CanonicalName = "trashStudents/alice-1", DeleteTime = null };

        var result = await advisor.AdviseAsync(ctx, new(), entity, null, new HandledResponse<UpdateResultBase<TrashStudent>>());

        Assert.Equal(AdviseResult.Continue, result);
    }

    [Fact]
    public async Task NonSoftDeleteEntity_Continues() {
        var advisor = new AdviceUpdateSoftDeleted<Student, Student, Student>();
        var ctx     = new AdviceContext(Mock.Of<IServiceProvider>());

        var result = await advisor.AdviseAsync(ctx, new(), new(), null, new HandledResponse<UpdateResultBase<Student>>());

        Assert.Equal(AdviseResult.Continue, result);
    }
}
