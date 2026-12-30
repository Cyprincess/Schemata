using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

public sealed partial class DefaultOperationServiceShould
{
    [Fact]
    public async Task Inline_Cancellation_Stops_Work_Before_A_Post_Commit_Advisor_And_Preserves_Its_Error() {
        var timeout = TimeSpan.FromSeconds(5);
        using var host = new CancellationTokenSource();
        var entered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var advisor = new Mock<IRepositoryCommittedAdvisor<SchemataJobExecution>>();
        var failure = new InvalidOperationException("committed inline cancellation advisor failed");
        var armed = false;
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<IRepository<SchemataJobExecution>>(),
                It.IsAny<MutationOptions>(), It.IsAny<CancellationToken>()))
            .Returns(async () => {
                if (armed) {
                    await exited.Task.WaitAsync(timeout);
                    throw failure;
                }
                return AdviseResult.Continue;
            });
        await using var fixture = new SchedulingFixture(configure: services => services.AddSingleton(advisor.Object));
        await fixture.InitializeAsync();
        var operations = fixture.Services.GetRequiredService<IOperationService>();
        var work = operations.ExecuteAsync("build report", async (operation, token) => {
            entered.SetResult(Assert.IsType<string>(operation.CanonicalName));
            try {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return null;
            } finally {
                exited.SetResult();
            }
        }, host.Token).AsTask();
        try {
            var name = await entered.Task.WaitAsync(timeout);
            armed = true;
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => operations.CancelAsync(name).AsTask()));
            var observed = await operations.WaitAsync(name);
            Assert.True(observed.Done);
            Assert.Equal(1, observed.Error?.Code);
        } finally {
            await host.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(timeout));
        }
    }

    [Fact]
    public async Task A_Wait_Deadline_Returns_The_Pending_Execution_Without_Cancelling_It() {
        await using var fixture = new SchedulingFixture();
        await fixture.InitializeAsync();
        var scheduler = fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var operations = fixture.Services.GetRequiredService<IOperationService>();
        var due = fixture.Clock.Now.AddHours(1);
        var execution = await scheduler.TriggerAsync<BlockingJob>(new JobContext { StartTime = due }, default);
        var name = Assert.IsType<string>(execution.CanonicalName);
        await using var scope = fixture.Services.CreateAsyncScope();
        var handler = new WaitOperationHandler(operations, fixture.Clock);
        var snapshot = await handler.HandleAsync(new() { CanonicalName = name, Timeout = TimeSpan.FromMilliseconds(5) },
            new AdviceContext(scope.ServiceProvider));
        Assert.Equal(name, snapshot.CanonicalName);
        Assert.False(snapshot.Done);
        Assert.False((await operations.GetAsync(name)).Done);
        Assert.False(fixture.BlockingJob.Entered.Task.IsCompleted);
    }
}
