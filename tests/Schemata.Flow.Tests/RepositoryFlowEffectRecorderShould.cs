using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Entities;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;

namespace Schemata.Flow.Tests;

/// <summary>
///     Verifies <see cref="RepositoryFlowEffectRecorder" /> commits intent records and settlements
///     in independent scopes without joining the caller's unit of work.
/// </summary>
public class RepositoryFlowEffectRecorderShould
{
    [Fact]
    public async Task Persist_Intent_In_Independent_Scope_Without_Joining_Outer_Unit_Of_Work() {
        var rows       = new List<SchemataFlowEffectIntent>();
        var repository = Repository(rows);
        var mutation   = Mutation(rows);
        await using var provider = BuildProvider(repository.Object, mutation.Object);
        var recorder   = new RepositoryFlowEffectRecorder(provider.GetRequiredService<IServiceScopeFactory>());
        var unit       = new Mock<IUnitOfWork>();

        var first  = await recorder.RecordIntentAsync(Intent("processes/p1/effects/0"), unit.Object, CancellationToken.None);
        var second = await recorder.RecordIntentAsync(Intent("processes/p1/effects/0"), unit.Object, CancellationToken.None);

        Assert.Equal(first.RequestId, second.RequestId);
        Assert.Equal(FlowEffectState.Recorded, second.State);
        Assert.Single(rows);
        repository.Verify(r => r.Join(It.IsAny<IUnitOfWork>()), Times.Never);
        mutation.Verify(
            m => m.CreateAsync(It.IsAny<SchemataFlowEffectIntent>(), null, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Persist_Outcome_Unknown_In_Independent_Scope_Without_Joining_Outer_Unit_Of_Work() {
        var rows       = new List<SchemataFlowEffectIntent>();
        var repository = Repository(rows);
        var mutation   = Mutation(rows);
        await using var provider = BuildProvider(repository.Object, mutation.Object);
        var recorder   = new RepositoryFlowEffectRecorder(provider.GetRequiredService<IServiceScopeFactory>());
        var unit       = new Mock<IUnitOfWork>();

        await recorder.RecordIntentAsync(Intent("processes/p1/effects/0"), unit.Object, CancellationToken.None);
        await recorder.RecordOutcomeUnknownAsync("processes/p1/effects/0", unit.Object, CancellationToken.None);

        var repeat = await recorder.RecordIntentAsync(Intent("processes/p1/effects/0"), unit.Object, CancellationToken.None);

        Assert.Equal(FlowEffectState.OutcomeUnknown, repeat.State);
        Assert.Single(rows);
        repository.Verify(r => r.Join(It.IsAny<IUnitOfWork>()), Times.Never);
        mutation.Verify(
            m => m.UpdateAsync(It.IsAny<SchemataFlowEffectIntent>(), null, Operations.Update, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Persist_Completion_In_Independent_Scope_And_Count_Only_Completed_Intents() {
        var rows       = new List<SchemataFlowEffectIntent>();
        var repository = Repository(rows);
        var mutation   = Mutation(rows);
        await using var provider = BuildProvider(repository.Object, mutation.Object);
        var recorder   = new RepositoryFlowEffectRecorder(provider.GetRequiredService<IServiceScopeFactory>());
        var unit       = new Mock<IUnitOfWork>();

        await recorder.RecordIntentAsync(Intent("processes/p1/effects/0"), unit.Object, CancellationToken.None);
        await recorder.RecordIntentAsync(Intent("processes/p1/effects/1"), unit.Object, CancellationToken.None);
        await recorder.RecordOutcomeUnknownAsync("processes/p1/effects/1", unit.Object, CancellationToken.None);

        Assert.Equal(0L, await recorder.CountIntentsAsync("processes/p1/tokens/t1", CancellationToken.None));

        await recorder.RecordCompletionAsync("processes/p1/effects/0", unit.Object, CancellationToken.None);

        Assert.Equal(1L, await recorder.CountIntentsAsync("processes/p1/tokens/t1", CancellationToken.None));
        var repeat = await recorder.RecordIntentAsync(Intent("processes/p1/effects/0"), unit.Object, CancellationToken.None);
        Assert.Equal(FlowEffectState.Completed, repeat.State);
    }

    [Fact]
    public async Task Return_The_Stored_Record_When_The_Request_Id_Already_Committed() {
        var committed = new SchemataFlowEffectIntent {
            RequestId = "processes/p1/effects/0",
            Process   = "processes/p1",
            Token     = "processes/p1/tokens/t1",
            Task      = "Enter_Call",
            State     = FlowEffectState.Completed,
        };
        var rows       = new List<SchemataFlowEffectIntent> { committed };
        var repository = Repository(rows);
        var mutation   = Mutation(rows);
        await using var provider = BuildProvider(repository.Object, mutation.Object);
        var recorder   = new RepositoryFlowEffectRecorder(provider.GetRequiredService<IServiceScopeFactory>());
        var unit       = new Mock<IUnitOfWork>();

        var record = await recorder.RecordIntentAsync(Intent("processes/p1/effects/0"), unit.Object, CancellationToken.None);

        Assert.Equal(FlowEffectState.Completed, record.State);
        Assert.Equal("Enter_Call", record.Task);
        Assert.True(record.IsExisting);
        mutation.Verify(
            m => m.CreateAsync(It.IsAny<SchemataFlowEffectIntent>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Commit_All_Effect_Transitions_Immediately_On_Multi_Writer_Unit_Of_Work_Before_Flush() {
        var rows       = new List<SchemataFlowEffectIntent>();
        var repository = Repository(rows);
        var mutation   = Mutation(rows);

        var unit = new Mock<IUnitOfWork<FakePostgresContext>>();
        unit.Setup(u => u.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        unit.Setup(u => u.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var processes = new Mock<IRepository<SchemataProcess>>();
        processes.Setup(r => r.Begin(It.IsAny<System.Data.IsolationLevel?>())).Returns(unit.Object);

        var services = new ServiceCollection();
        services.AddSingleton(processes.Object);
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessToken>>());
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessTransition>>());
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessSource>>());
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessCompensation>>());
        services.AddScoped(_ => new FakePostgresContext());
        services.AddScoped(_ => repository.Object);
        services.AddScoped(_ => mutation.Object);
        services.AddScoped<IFlowEffectRecorder, RepositoryFlowEffectRecorder>();
        await using var provider = services.BuildServiceProvider();

        var persistence = new ProcessPersistence();
        var committedBeforeFlush = false;
        await persistence.ExecuteAsync(provider, async (scope, ct) => {
            var recorder = provider.GetRequiredService<IFlowEffectRecorder>();

            await recorder.RecordIntentAsync(Intent("processes/p1/effects/0"), scope.UnitOfWork, ct);
            mutation.Verify(
                m => m.CreateAsync(It.IsAny<SchemataFlowEffectIntent>(), null, It.IsAny<CancellationToken>()),
                Times.Once);

            await recorder.RecordCompletionAsync("processes/p1/effects/0", scope.UnitOfWork, ct);
            mutation.Verify(
                m => m.UpdateAsync(It.IsAny<SchemataFlowEffectIntent>(), null, Operations.Update, It.IsAny<CancellationToken>()),
                Times.Once);

            await recorder.RecordIntentAsync(Intent("processes/p1/effects/1"), scope.UnitOfWork, ct);
            await recorder.RecordOutcomeUnknownAsync("processes/p1/effects/1", scope.UnitOfWork, ct);
            mutation.Verify(
                m => m.CreateAsync(It.IsAny<SchemataFlowEffectIntent>(), null, It.IsAny<CancellationToken>()),
                Times.Exactly(2));
            mutation.Verify(
                m => m.UpdateAsync(It.IsAny<SchemataFlowEffectIntent>(), null, Operations.Update, It.IsAny<CancellationToken>()),
                Times.Exactly(2));

            // CommitAsync has not run yet, proving writes were committed immediately rather than deferred.
            unit.Verify(u => u.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
            committedBeforeFlush = true;
        }, CancellationToken.None);

        Assert.True(committedBeforeFlush);
        unit.VerifyGet(u => u.Context, Times.Never);
    }

    [Fact]
    public async Task Defer_And_Flush_Sqlite_Intents_When_Only_Func_Context_Factory_Is_Registered() {
        var rows       = new List<SchemataFlowEffectIntent>();
        var repository = Repository(rows);
        var mutation   = Mutation(rows);

        var unit = new Mock<IUnitOfWork<FakeSqliteFactoryContext>>();
        unit.Setup(u => u.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        unit.Setup(u => u.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var processes = new Mock<IRepository<SchemataProcess>>();
        processes.Setup(r => r.Begin(It.IsAny<System.Data.IsolationLevel?>())).Returns(unit.Object);

        var createdCount  = 0;
        var disposedCount = 0;

        var services = new ServiceCollection();
        services.AddSingleton(processes.Object);
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessToken>>());
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessTransition>>());
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessSource>>());
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessCompensation>>());
        services.AddScoped<Func<FakeSqliteFactoryContext>>(_ => () => {
            createdCount++;
            return new(() => disposedCount++);
        });
        services.AddScoped(_ => repository.Object);
        services.AddScoped(_ => mutation.Object);
        services.AddScoped<IFlowEffectRecorder, RepositoryFlowEffectRecorder>();
        await using var provider = services.BuildServiceProvider();

        var persistence = new ProcessPersistence();
        await persistence.ExecuteAsync(provider, async (scope, ct) => {
            var recorder = provider.GetRequiredService<IFlowEffectRecorder>();

            await recorder.RecordIntentAsync(Intent("processes/p1/effects/0"), scope.UnitOfWork, ct);
            await recorder.RecordCompletionAsync("processes/p1/effects/0", scope.UnitOfWork, ct);

            // Writes remain deferred while the outer transaction is open.
            mutation.Verify(
                m => m.CreateAsync(It.IsAny<SchemataFlowEffectIntent>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()),
                Times.Never);
            mutation.Verify(
                m => m.UpdateAsync(It.IsAny<SchemataFlowEffectIntent>(), It.IsAny<IUnitOfWork?>(), Operations.Update, It.IsAny<CancellationToken>()),
                Times.Never);
        }, CancellationToken.None);

        Assert.True(createdCount > 0);
        Assert.Equal(createdCount, disposedCount);
        mutation.Verify(
            m => m.CreateAsync(It.IsAny<SchemataFlowEffectIntent>(), null, It.IsAny<CancellationToken>()),
            Times.Once);
        mutation.Verify(
            m => m.UpdateAsync(It.IsAny<SchemataFlowEffectIntent>(), null, Operations.Update, It.IsAny<CancellationToken>()),
            Times.Once);
        unit.VerifyGet(u => u.Context, Times.Never);
    }

    public sealed class FakePostgresContext
    {
        public FakeDatabase Database { get; } = new();

        public sealed class FakeDatabase
        {
            public string ProviderName => "Npgsql.EntityFrameworkCore.PostgreSQL";
        }
    }

    public sealed class FakeSqliteFactoryContext(Action onDispose) : IDisposable
    {
        public FakeProvider DataProvider { get; } = new();

        public void Dispose() { onDispose(); }

        public sealed class FakeProvider
        {
            public string Name => "SQLite.MS";
        }
    }

    private static ServiceProvider BuildProvider(
        IRepository<SchemataFlowEffectIntent>       repository,
        IResourceMutation<SchemataFlowEffectIntent> mutation
    ) {
        var services = new ServiceCollection();
        services.AddScoped(_ => repository);
        services.AddScoped(_ => mutation);
        return services.BuildServiceProvider();
    }

    private static FlowEffectIntent Intent(string requestId) {
        return new() {
            RequestId = requestId,
            Process   = "processes/p1",
            Token     = "processes/p1/tokens/t1",
            Task      = "Enter_Call",
        };
    }

    private static Mock<IRepository<SchemataFlowEffectIntent>> Repository(List<SchemataFlowEffectIntent> data) {
        var repository = new Mock<IRepository<SchemataFlowEffectIntent>>();
        repository.Setup(r => r.Join(It.IsAny<IUnitOfWork>()));
        repository.Setup(r => r.FirstOrDefaultAsync(
                          It.IsAny<Func<IQueryable<SchemataFlowEffectIntent>, IQueryable<SchemataFlowEffectIntent>>>(),
                          It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<SchemataFlowEffectIntent>, IQueryable<SchemataFlowEffectIntent>> predicate,
                            CancellationToken _, QueryOptions _) => new ValueTask<SchemataFlowEffectIntent?>(
                                predicate(data.AsQueryable()).FirstOrDefault()));
        repository.Setup(r => r.LongCountAsync(
                          It.IsAny<Func<IQueryable<SchemataFlowEffectIntent>, IQueryable<SchemataFlowEffectIntent>>>(),
                          It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<SchemataFlowEffectIntent>, IQueryable<SchemataFlowEffectIntent>> predicate,
                            CancellationToken _, QueryOptions _) => new ValueTask<long>(
                                predicate(data.AsQueryable()).LongCount()));
        return repository;
    }

    private static Mock<IResourceMutation<SchemataFlowEffectIntent>> Mutation(List<SchemataFlowEffectIntent> created) {
        var mutation = new Mock<IResourceMutation<SchemataFlowEffectIntent>>();
        mutation.Setup(m => m.CreateAsync(
                        It.IsAny<SchemataFlowEffectIntent>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()))
                .Callback((SchemataFlowEffectIntent row, IUnitOfWork? _, CancellationToken _) => created.Add(row))
                .ReturnsAsync(MutationResult.Applied);
        mutation.Setup(m => m.UpdateAsync(
                        It.IsAny<SchemataFlowEffectIntent>(), It.IsAny<IUnitOfWork?>(), It.IsAny<Operations>(),
                        It.IsAny<CancellationToken>()))
                .ReturnsAsync(MutationResult.Applied);
        return mutation;
    }
}
