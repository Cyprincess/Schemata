using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;
using RepositoryFlowEffectRecorder = Schemata.Flow.Foundation.RepositoryFlowEffectRecorder<Schemata.Flow.Skeleton.Entities.SchemataFlowEffectIntent>;

namespace Schemata.Flow.Foundation.Tests;

public class RepositoryFlowEffectRecorderShould
{
    private const string Process = "processes/p1";
    private const string Token = "processes/p1/tokens/t1";
    private const string First = Token + "/effects/0";
    private const string Second = Token + "/effects/1";

    [Fact]
    public async Task Commit_The_Claim_Once_Without_Using_The_Caller_Work() {
        var fixture = new RecorderFixture();
        var outer = new Mock<IUnitOfWork>(MockBehavior.Strict);

        var first = await fixture.Recorder.RecordIntentAsync(Intent(First), outer.Object, default);
        var repeated = await fixture.Recorder.RecordIntentAsync(Intent(First), outer.Object, default);

        Assert.Equal((First, FlowEffectState.Recorded, false), (first.RequestId, first.State, first.IsExisting));
        Assert.Equal((First, FlowEffectState.Recorded, true), (repeated.RequestId, repeated.State, repeated.IsExisting));
        Assert.Equal(First, Assert.Single(fixture.Rows).RequestId);
        fixture.AssertDisposedScopes(2);
        var scope = fixture.Scopes[0];
        scope.Mutation.Verify(mutation => mutation.CreateAsync(
            It.IsAny<SchemataFlowEffectIntent>(), scope.Claim.Object, CancellationToken.None), Times.Once);
        scope.Claim.Verify(unit => unit.CommitAsync(CancellationToken.None), Times.Once);
        fixture.Scopes[1].Mutation.VerifyNoOtherCalls();
        outer.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Publish_Unknown_Outcome_In_Its_Own_Scope() {
        var fixture = new RecorderFixture();
        var outer = new Mock<IUnitOfWork>(MockBehavior.Strict);
        await fixture.Recorder.RecordIntentAsync(Intent(First), outer.Object, default);

        await fixture.Recorder.RecordOutcomeUnknownAsync(First, default);
        var repeated = await fixture.Recorder.RecordIntentAsync(Intent(First), outer.Object, default);

        Assert.Equal(FlowEffectState.OutcomeUnknown, repeated.State);
        Assert.Equal(FlowEffectState.OutcomeUnknown, Assert.Single(fixture.Rows).State);
        fixture.AssertDisposedScopes(3);
        fixture.Scopes[1].Mutation.Verify(mutation => mutation.UpdateAsync(
            It.Is<SchemataFlowEffectIntent>(row => row.RequestId == First && row.State == FlowEffectState.OutcomeUnknown),
            null, Operations.Update, CancellationToken.None), Times.Once);
        outer.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Count_Only_Completed_Effects_For_The_Requested_Token() {
        var fixture = new RecorderFixture(Stored(Token + "-other", FlowEffectState.Completed));
        var outer = new Mock<IUnitOfWork>(MockBehavior.Strict);
        await fixture.Recorder.RecordIntentAsync(Intent(First), outer.Object, default);
        await fixture.Recorder.RecordIntentAsync(Intent(Second), outer.Object, default);
        await fixture.Recorder.RecordOutcomeUnknownAsync(Second, default);

        Assert.Equal(0L, await fixture.Recorder.CountIntentsAsync(Token, default));
        await fixture.Recorder.RecordCompletionAsync(First, outer.Object, default);

        Assert.Equal(1L, await fixture.Recorder.CountIntentsAsync(Token, default));
        var repeated = await fixture.Recorder.RecordIntentAsync(Intent(First), outer.Object, default);
        Assert.Equal(FlowEffectState.Completed, repeated.State);
        fixture.AssertDisposedScopes(7);
        fixture.Scopes[4].Mutation.Verify(mutation => mutation.UpdateAsync(
            It.Is<SchemataFlowEffectIntent>(row => row.RequestId == First && row.State == FlowEffectState.Completed),
            null, Operations.Update, CancellationToken.None), Times.Once);
        outer.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Return_The_Stored_Effect_When_The_Request_Id_Has_Committed() {
        var fixture = new RecorderFixture(Stored(Token, FlowEffectState.Completed));

        var record = await fixture.Recorder.RecordIntentAsync(Intent(First), Mock.Of<IUnitOfWork>(), default);

        Assert.Equal((First, "Enter_Stored", FlowEffectState.Completed, true),
            (record.RequestId, record.Task, record.State, record.IsExisting));
        fixture.AssertDisposedScopes(1);
        fixture.Scopes[0].Mutation.VerifyNoOtherCalls();
        fixture.Scopes[0].Claim.Verify(unit => unit.CommitAsync(CancellationToken.None), Times.Never);
    }

    [Fact]
    public async Task Reject_An_Intent_That_The_Repository_Did_Not_Apply() {
        var fixture = new RecorderFixture { ClaimResult = MutationResult.NoWrite };

        await Assert.ThrowsAsync<FailedPreconditionException>(() => fixture.Recorder.RecordIntentAsync(
            Intent(First), Mock.Of<IUnitOfWork>(), default).AsTask());

        Assert.Empty(fixture.Rows);
        fixture.AssertDisposedScopes(1);
        var scope = fixture.Scopes[0];
        scope.Mutation.Verify(mutation => mutation.CreateAsync(
            It.Is<SchemataFlowEffectIntent>(row => row.RequestId == First && row.Token == Token && row.State == FlowEffectState.Recorded),
            scope.Claim.Object, CancellationToken.None), Times.Once);
        scope.Claim.Verify(unit => unit.CommitAsync(CancellationToken.None), Times.Never);
    }

    [Fact]
    public async Task Leave_Already_Settled_Effects_Unchanged() {
        var fixture = new RecorderFixture();
        var outer = Mock.Of<IUnitOfWork>();
        await fixture.Recorder.RecordIntentAsync(Intent(First), outer, default);
        await fixture.Recorder.RecordCompletionAsync(First, outer, default);
        await fixture.Recorder.RecordCompletionAsync(First, outer, default);
        await fixture.Recorder.RecordOutcomeUnknownAsync(First, default);
        await fixture.Recorder.RecordIntentAsync(Intent(Second), outer, default);
        await fixture.Recorder.RecordOutcomeUnknownAsync(Second, default);
        await fixture.Recorder.RecordOutcomeUnknownAsync(Second, default);

        Assert.Equal([(First, FlowEffectState.Completed), (Second, FlowEffectState.OutcomeUnknown)],
            fixture.Rows.Select(row => (row.RequestId, row.State)));
        fixture.AssertDisposedScopes(7);
        fixture.Scopes[2].Mutation.VerifyNoOtherCalls();
        fixture.Scopes[3].Mutation.VerifyNoOtherCalls();
        fixture.Scopes[6].Mutation.VerifyNoOtherCalls();
    }

    private static FlowEffectIntent Intent(string requestId) => new() {
        RequestId = requestId, Process = Process, Token = Token, Task = "Enter_Call",
    };

    private static SchemataFlowEffectIntent Stored(string token, FlowEffectState state) => new() {
        RequestId = token + "/effects/0", Process = Process, Token = token, Task = "Enter_Stored", State = state,
    };

    private sealed class RecorderFixture
    {
        private readonly Dictionary<string, SchemataFlowEffectIntent> _rows;

        public RecorderFixture(params SchemataFlowEffectIntent[] initial) {
            _rows = initial.ToDictionary(row => row.RequestId, StringComparer.Ordinal);
            var factory = new Mock<IServiceScopeFactory>(MockBehavior.Strict);
            factory.Setup(value => value.CreateScope()).Returns(OpenScope);
            Recorder = new(factory.Object);
        }

        public RepositoryFlowEffectRecorder Recorder { get; }
        public MutationResult ClaimResult { get; init; } = MutationResult.Applied;
        public IReadOnlyCollection<SchemataFlowEffectIntent> Rows => _rows.Values;
        public List<OperationScope> Scopes { get; } = [];

        public void AssertDisposedScopes(int count) {
            Assert.Equal(count, Scopes.Count);
            Assert.All(Scopes, scope => scope.Lifetime.Verify(value => value.DisposeAsync(), Times.Once));
        }

        private IServiceScope OpenScope() {
            SchemataFlowEffectIntent? staged = null;
            var claim = new Mock<IUnitOfWork>(MockBehavior.Strict);
            claim.Setup(unit => unit.CommitAsync(CancellationToken.None)).Callback(() => _rows.Add(staged!.RequestId, staged)).Returns(Task.CompletedTask);
            claim.Setup(unit => unit.DisposeAsync()).Returns(ValueTask.CompletedTask);

            var repository = new Mock<IRepository<SchemataFlowEffectIntent>>(MockBehavior.Strict);
            repository.Setup(value => value.Begin(IsolationLevel.Serializable)).Returns(claim.Object);
            repository.Setup(value => value.FirstOrDefaultAsync(
                It.IsAny<Func<IQueryable<SchemataFlowEffectIntent>, IQueryable<SchemataFlowEffectIntent>>>(),
                CancellationToken.None, It.Is<QueryOptions>(options => options.IgnoreCache)))
                      .Returns((Func<IQueryable<SchemataFlowEffectIntent>, IQueryable<SchemataFlowEffectIntent>> filter, CancellationToken _, QueryOptions _) =>
                          ValueTask.FromResult(filter(_rows.Values.AsQueryable()).Select(row => new SchemataFlowEffectIntent {
                              RequestId = row.RequestId, Process = row.Process, Token = row.Token, Task = row.Task, State = row.State,
                          }).FirstOrDefault()));
            repository.Setup(value => value.LongCountAsync(
                It.IsAny<Func<IQueryable<SchemataFlowEffectIntent>, IQueryable<SchemataFlowEffectIntent>>>(), CancellationToken.None, default))
                      .Returns((Func<IQueryable<SchemataFlowEffectIntent>, IQueryable<SchemataFlowEffectIntent>> filter, CancellationToken _, QueryOptions _) =>
                          ValueTask.FromResult(filter(_rows.Values.AsQueryable()).LongCount()));

            var mutation = new Mock<IResourceMutation<SchemataFlowEffectIntent>>(MockBehavior.Strict);
            mutation.Setup(value => value.CreateAsync(It.IsAny<SchemataFlowEffectIntent>(), claim.Object, CancellationToken.None))
                    .Callback((SchemataFlowEffectIntent row, IUnitOfWork? _, CancellationToken _) => staged = row)
                    .ReturnsAsync(ClaimResult);
            mutation.Setup(value => value.UpdateAsync(It.IsAny<SchemataFlowEffectIntent>(), null, Operations.Update, CancellationToken.None))
                    .Callback((SchemataFlowEffectIntent row, IUnitOfWork? _, Operations _, CancellationToken _) => _rows[row.RequestId] = row)
                    .ReturnsAsync(MutationResult.Applied);

            var services = new Mock<IServiceProvider>(MockBehavior.Strict);
            services.Setup(value => value.GetService(typeof(IRepository<SchemataFlowEffectIntent>))).Returns(repository.Object);
            services.Setup(value => value.GetService(typeof(IResourceMutation<SchemataFlowEffectIntent>))).Returns(mutation.Object);
            var scope = new Mock<IServiceScope>(MockBehavior.Strict);
            var lifetime = scope.As<IAsyncDisposable>();
            lifetime.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
            scope.SetupGet(value => value.ServiceProvider).Returns(services.Object);
            Scopes.Add(new(claim, mutation, lifetime));
            return scope.Object;
        }
    }

    private sealed record OperationScope(Mock<IUnitOfWork> Claim, Mock<IResourceMutation<SchemataFlowEffectIntent>> Mutation, Mock<IAsyncDisposable> Lifetime);
}
