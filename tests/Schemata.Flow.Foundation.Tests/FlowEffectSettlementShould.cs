using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;
using ProcessPersistence = Schemata.Flow.Foundation.ProcessPersistence<
    Schemata.Flow.Skeleton.Entities.SchemataProcess,
    Schemata.Flow.Skeleton.Entities.SchemataProcessToken,
    Schemata.Flow.Skeleton.Entities.SchemataProcessTransition,
    Schemata.Flow.Skeleton.Entities.SchemataProcessCompensation,
    Schemata.Flow.Skeleton.Entities.SchemataProcessSource>;

namespace Schemata.Flow.Foundation.Tests;

public class FlowEffectSettlementShould
{
    [Fact]
    public async Task Unknown_Outcome_After_Commit_Entry_And_Disposal_Failure_Skip_Explicit_Rollback_And_Preserve_Order() {
        var events = new List<string>();
        var unit   = new Mock<IUnitOfWork>();
        unit.Setup(u => u.CommitAsync(It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("commit"))
            .ThrowsAsync(new FlowEffectOutcomeUnknownException(
                new Dictionary<string, string?> { ["request"] = "processes/p1/tokens/t1/effects/0" }));
        unit.Setup(u => u.RollbackAsync(It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("rollback"))
            .Returns(Task.CompletedTask);
        unit.Setup(u => u.DisposeAsync())
            .Callback(() => events.Add("dispose"))
            .Throws(new InvalidOperationException("uow dispose failed"));

        var recorder = new Mock<IFlowEffectRecorder>();
        recorder.Setup(r => r.RecordOutcomeUnknownAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback((string id, CancellationToken _) => events.Add($"settle:{id}"))
                .Returns(ValueTask.CompletedTask);

        await using var provider = PersistenceProviderWithMocks(unit.Object, recorder.Object);
        var persistence = new ProcessPersistence();

        var error = await Assert.ThrowsAsync<AggregateException>(() => persistence.ExecuteAsync(
            provider,
            (scope, _) => {
                scope.EffectWrites.RecordOutcomeUnknown("processes/p1/tokens/t1/effects/0");
                return Task.CompletedTask;
            },
            CancellationToken.None));

        Assert.Equal(2, error.InnerExceptions.Count);
        Assert.IsType<FlowEffectOutcomeUnknownException>(error.InnerExceptions[0]);
        Assert.Equal("uow dispose failed", error.InnerExceptions[1].Message);
        unit.Verify(u => u.RollbackAsync(It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(["commit", "dispose", "settle:processes/p1/tokens/t1/effects/0"], events);
    }

    [Fact]
    public async Task Interleaved_And_Reentrant_Invocations_Isolate_Unknown_Effect_Write_Sets() {
        var settledByOwner = new List<string>();
        var aInWork        = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bInWork        = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA       = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseB       = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uowDisposed    = new Dictionary<string, bool>(StringComparer.Ordinal);
        var persistence    = new ProcessPersistence();

        ServiceProvider? provider = null;
        var currentUowIndex = 0;
        var names = new[] { "A", "B", "C" };
        var processes = new Mock<IRepository<SchemataProcess>>();
        processes.Setup(r => r.Begin(It.IsAny<System.Data.IsolationLevel?>()))
                 .Returns(() => {
                     var label = names[Interlocked.Increment(ref currentUowIndex) - 1];
                     uowDisposed[label] = false;
                     var unit = new Mock<IUnitOfWork>();
                     unit.Setup(u => u.RollbackAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
                     unit.Setup(u => u.DisposeAsync())
                         .Callback(() => uowDisposed[label] = true)
                         .Returns(ValueTask.CompletedTask);
                     return unit.Object;
                 });

        var recorder = new Mock<IFlowEffectRecorder>();
        recorder.Setup(r => r.RecordOutcomeUnknownAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(async (string id, CancellationToken _) => {
                    var owner = id.Split('/')[0];
                    Assert.True(uowDisposed[owner]);
                    settledByOwner.Add(id);

                    if (id == "A/effects/0") {
                        // Reenter ProcessPersistence during A's settlement with a third invocation C.
                        await Assert.ThrowsAsync<FlowEffectOutcomeUnknownException>(() => persistence.ExecuteAsync(
                            provider!,
                            (scopeC, _) => {
                                scopeC.EffectWrites.RecordOutcomeUnknown("C/effects/0");
                                throw new FlowEffectOutcomeUnknownException(new Dictionary<string, string?> { ["request"] = "C/effects/0" });
                            },
                            CancellationToken.None));
                    }
                });

        var services = new ServiceCollection();
        services.AddSingleton(processes.Object);
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessToken>>());
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessTransition>>());
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessSource>>());
        services.AddSingleton(Mock.Of<IRepository<SchemataProcessCompensation>>());
        services.AddSingleton(recorder.Object);
        provider = services.BuildServiceProvider();

        await using (provider) {
            var taskA = Assert.ThrowsAsync<FlowEffectOutcomeUnknownException>(() => persistence.ExecuteAsync(
                provider,
                async (scopeA, _) => {
                    scopeA.EffectWrites.RecordOutcomeUnknown("A/effects/0");
                    aInWork.SetResult();
                    await releaseA.Task;
                    throw new FlowEffectOutcomeUnknownException(new Dictionary<string, string?> { ["request"] = "A/effects/0" });
                },
                CancellationToken.None));

            Task? taskB = null;
            var timeout = TimeSpan.FromSeconds(5);
            try {
                await aInWork.Task.WaitAsync(timeout);
                taskB = persistence.ExecuteAsync(
                    provider,
                    async (scopeB, _) => {
                        scopeB.EffectWrites.RecordOutcomeUnknown("B/effects/0");
                        bInWork.SetResult();
                        await releaseB.Task;
                        throw new FlowEffectOutcomeUnknownException(new Dictionary<string, string?> { ["request"] = "B/effects/0" });
                    },
                    CancellationToken.None);
                await bInWork.Task.WaitAsync(timeout);

                releaseA.SetResult();
                await taskA.WaitAsync(timeout);
                Assert.Equal(["A/effects/0", "C/effects/0"], settledByOwner);
            } finally {
                releaseA.TrySetResult();
                releaseB.TrySetResult();
                if (taskB is not null) {
                    await Assert.ThrowsAsync<FlowEffectOutcomeUnknownException>(() => taskB.WaitAsync(timeout));
                }
                await taskA.WaitAsync(timeout);
            }
            Assert.Equal(["A/effects/0", "C/effects/0", "B/effects/0"], settledByOwner);
        }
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
}
