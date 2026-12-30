using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Tests.Shared;
using Xunit;
using RepositoryFlowEffectRecorder = Schemata.Flow.Foundation.RepositoryFlowEffectRecorder<Schemata.Flow.Skeleton.Entities.SchemataFlowEffectIntent>;

namespace Schemata.Flow.Foundation.Integration.Tests;

public class FlowEffectPersistenceShould
{
    [Fact]
    public async Task Rejected_Effect_Completion_Prevents_The_Process_Commit() {
        var unit = new Mock<IUnitOfWork>();
        unit.Setup(u => u.RollbackAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        unit.Setup(u => u.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var provider = PersistenceProvider(unit.Object, "effect completion rejected");
        await using (provider) {
            var persistence = new ProcessPersistence();
            var definition  = Work(_ => ValueTask.CompletedTask);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => persistence.ExecuteAsync(
                provider,
                async (scope, ct) => {
                    var context = FlowTestCreation.Context(scope.UnitOfWork, provider);
                    await FlowTaskInvocation.InvokeAsync(definition, new(), new() { CanonicalName = "processes/p1" },
                        new() { CanonicalName = "processes/p1/tokens/current" }, context, null, ct);
                },
                CancellationToken.None));

            Assert.Equal("effect completion rejected", error.Message);
            unit.Verify(u => u.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
            unit.Verify(u => u.RollbackAsync(It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Fact]
    public async Task Preserve_Both_Failures_When_Recording_An_Unknown_Outcome_Is_Rejected() {
        var unit = new Mock<IUnitOfWork>();
        unit.Setup(u => u.RollbackAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        unit.Setup(u => u.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var provider = PersistenceProvider(unit.Object, "effect outcome write rejected");
        await using (provider) {
            var persistence = new ProcessPersistence();
            var definition = Work(context => {
                context.ReportOutcomeUnknown();
                return ValueTask.CompletedTask;
            });

            var error = await Assert.ThrowsAsync<AggregateException>(() => persistence.ExecuteAsync(
                provider,
                async (scope, ct) => {
                    var context = FlowTestCreation.Context(scope.UnitOfWork, provider, effectWrites: scope.EffectWrites);
                    await FlowTaskInvocation.InvokeAsync(definition, new(), new() { CanonicalName = "processes/p1" },
                        new() { CanonicalName = "processes/p1/tokens/current" }, context, null, ct);
                },
                CancellationToken.None));

            Assert.Equal(2, error.InnerExceptions.Count);
            Assert.IsType<FlowEffectOutcomeUnknownException>(error.InnerExceptions[0]);
            Assert.Equal("effect outcome write rejected", error.InnerExceptions[1].Message);
            unit.Verify(u => u.RollbackAsync(It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Fact]
    public async Task Unknown_Body_Outcome_Rollback_And_Settlement_Failures_Preserve_Order_After_Disposal() {
        var events    = new List<string>();
        var bodyCalls = 0;
        var unit      = new Mock<IUnitOfWork>();
        unit.Setup(u => u.RollbackAsync(It.IsAny<CancellationToken>()))
            .Callback((CancellationToken token) => {
                Assert.False(token.IsCancellationRequested);
                events.Add("rollback");
            })
            .ThrowsAsync(new InvalidOperationException("rollback failed"));
        unit.Setup(u => u.DisposeAsync())
            .Callback(() => events.Add("dispose"))
            .Returns(ValueTask.CompletedTask);

        var recorder = new Mock<IFlowEffectRecorder>();
        recorder.Setup(r => r.RecordIntentAsync(It.IsAny<FlowEffectIntent>(), It.IsAny<IUnitOfWork>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((FlowEffectIntent intent, IUnitOfWork _, CancellationToken _) => intent);
        recorder.Setup(r => r.RecordOutcomeUnknownAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((string id, CancellationToken token) => {
                    Assert.False(token.IsCancellationRequested);
                    events.Add($"settle:{id}");
                    return ValueTask.FromException(new InvalidOperationException($"settlement failed:{id}"));
                });

        using var cts = new CancellationTokenSource();
        await using var provider = PersistenceProviderWithMocks(unit.Object, recorder.Object);
        var persistence = new ProcessPersistence();
        string? bodyRequestId = null;
        var definition = Work(context => {
            bodyCalls++;
            bodyRequestId = context.RequestId;
            cts.Cancel();
            context.ReportOutcomeUnknown();
            return ValueTask.CompletedTask;
        });

        var error = await Assert.ThrowsAsync<AggregateException>(() => persistence.ExecuteAsync(
            provider,
            async (scope, ct) => {
                scope.EffectWrites.RecordOutcomeUnknown("processes/p1/tokens/prior/effects/0");
                var context = FlowTestCreation.Context(scope.UnitOfWork, provider, effectWrites: scope.EffectWrites);
                await FlowTaskInvocation.InvokeAsync(definition, new(), new() { CanonicalName = "processes/p1" },
                        new() { CanonicalName = "processes/p1/tokens/current" }, context, null, ct);
            },
            cts.Token));

        Assert.Equal(1, bodyCalls);
        Assert.NotNull(bodyRequestId);
        Assert.Equal(4, error.InnerExceptions.Count);
        Assert.IsType<FlowEffectOutcomeUnknownException>(error.InnerExceptions[0]);
        Assert.Equal("rollback failed", error.InnerExceptions[1].Message);
        Assert.Equal("settlement failed:processes/p1/tokens/prior/effects/0", error.InnerExceptions[2].Message);
        Assert.Equal($"settlement failed:{bodyRequestId}", error.InnerExceptions[3].Message);
        Assert.Equal(
            ["rollback", "dispose", "settle:processes/p1/tokens/prior/effects/0", $"settle:{bodyRequestId}"],
            events);
        unit.Verify(u => u.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Unknown_Body_Outcome_And_Disposal_Failure_Settle_After_Disposal_In_Order() {
        var events = new List<string>();
        var unit   = new Mock<IUnitOfWork>();
        unit.Setup(u => u.RollbackAsync(It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("rollback"))
            .Returns(Task.CompletedTask);
        unit.Setup(u => u.DisposeAsync())
            .Callback(() => events.Add("dispose"))
            .Throws(new InvalidOperationException("dispose failed"));

        var recorder = new Mock<IFlowEffectRecorder>();
        recorder.Setup(r => r.RecordIntentAsync(It.IsAny<FlowEffectIntent>(), It.IsAny<IUnitOfWork>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((FlowEffectIntent intent, IUnitOfWork _, CancellationToken _) => intent);
        recorder.Setup(r => r.RecordOutcomeUnknownAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((string id, CancellationToken _) => {
                    events.Add($"settle:{id}");
                    return ValueTask.FromException(new InvalidOperationException($"settle failed:{id}"));
                });

        await using var provider = PersistenceProviderWithMocks(unit.Object, recorder.Object);
        var persistence = new ProcessPersistence();
        string? bodyRequestId = null;
        var definition = Work(context => {
            bodyRequestId = context.RequestId;
            context.ReportOutcomeUnknown();
            return ValueTask.CompletedTask;
        });

        var error = await Assert.ThrowsAsync<AggregateException>(() => persistence.ExecuteAsync(
            provider,
            async (scope, ct) => {
                var context = FlowTestCreation.Context(scope.UnitOfWork, provider, effectWrites: scope.EffectWrites);
                await FlowTaskInvocation.InvokeAsync(definition, new(), new() { CanonicalName = "processes/p1" },
                        new() { CanonicalName = "processes/p1/tokens/current" }, context, null, ct);
            },
            CancellationToken.None));

        Assert.NotNull(bodyRequestId);
        Assert.Equal(3, error.InnerExceptions.Count);
        Assert.IsType<FlowEffectOutcomeUnknownException>(error.InnerExceptions[0]);
        Assert.Equal("dispose failed", error.InnerExceptions[1].Message);
        Assert.Equal($"settle failed:{bodyRequestId}", error.InnerExceptions[2].Message);
        Assert.Equal(["rollback", "dispose", $"settle:{bodyRequestId}"], events);
    }

    private static ServiceProvider PersistenceProviderWithMocks(IUnitOfWork unitOfWork, IFlowEffectRecorder recorder) {
        var processes = new Mock<IRepository<SchemataProcess>>();
        processes.Setup(r => r.Begin(It.IsAny<System.Data.IsolationLevel?>())).Returns(unitOfWork);

        var services = new ServiceCollection();
        services.AddSingleton(processes.Object);
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessToken>>());
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessTransition>>());
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessSource>>());
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessCompensation>>());
        services.AddSingleton(recorder);
        return services.BuildServiceProvider();
    }

    private static ServiceProvider PersistenceProvider(IUnitOfWork unitOfWork, string updateFailureMessage) {
        var rows = new List<SchemataFlowEffectIntent>();
        var intents = new Mock<IRepository<SchemataFlowEffectIntent>>();
        intents.Setup(r => r.Begin(It.IsAny<System.Data.IsolationLevel?>())).Returns(Mock.Of<IUnitOfWork>());
        intents.Setup(r => r.FirstOrDefaultAsync(
                          It.IsAny<Func<IQueryable<SchemataFlowEffectIntent>, IQueryable<SchemataFlowEffectIntent>>>(),
                          It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
               .Returns((Func<IQueryable<SchemataFlowEffectIntent>, IQueryable<SchemataFlowEffectIntent>> predicate,
                         CancellationToken _, QueryOptions _) => new ValueTask<SchemataFlowEffectIntent?>(
                             predicate(rows.AsQueryable()).FirstOrDefault()));

        var mutation = new Mock<IResourceMutation<SchemataFlowEffectIntent>>();
        mutation.Setup(m => m.CreateAsync(
                        It.IsAny<SchemataFlowEffectIntent>(), It.Is<IUnitOfWork>(u => u != unitOfWork), It.IsAny<CancellationToken>()))
                .Callback((SchemataFlowEffectIntent row, IUnitOfWork? _, CancellationToken _) => rows.Add(row))
                .ReturnsAsync(MutationResult.Applied);
        mutation.Setup(m => m.UpdateAsync(
                        It.IsAny<SchemataFlowEffectIntent>(), null, Schemata.Abstractions.Entities.Operations.Update,
                        It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException(updateFailureMessage));

        var processes = new Mock<IRepository<SchemataProcess>>();
        processes.Setup(r => r.Begin(It.IsAny<System.Data.IsolationLevel?>())).Returns(unitOfWork);

        var services = new ServiceCollection();
        services.AddSingleton(processes.Object);
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessToken>>());
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessTransition>>());
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessSource>>());
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessCompensation>>());
        services.AddScoped(_ => intents.Object);
        services.AddScoped(_ => mutation.Object);
        services.AddScoped<IFlowEffectRecorder, RepositoryFlowEffectRecorder>();
        return services.BuildServiceProvider();
    }

    private static ProcedureTask Work(Func<FlowTaskContext, ValueTask> body) =>
        new() { Name = "Enter_Work", Body = (context, _) => body(context) };
}
