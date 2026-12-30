using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Dispatch.Runtime;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Advisors;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

/// <summary>
///     Asserts <see cref="JobExecutionDispatcher{TJob,TExecution}" /> restores the authorized
///     execution context once per row scope, shares the resulting <see cref="AdviceContext" />
///     and scoped instances between advisors and <see cref="IScheduledJob" />, isolates rows,
///     and routes restoration failures through settlement without entering the body.
/// </summary>
public class JobExecutionAdviceContextShould
{
    [Fact]
    public async Task Dispatch_Restores_Row_Scope_And_Shares_AdviceContext_And_Scoped_Probe_Between_Advisor_And_Job() {
        var first = new SchemataJobExecution {
            Uid = Guid.NewGuid(), JobKey = "jobs.context", State = ExecutionState.Pending,
            StartTime = DateTime.UtcNow.AddMinutes(-1),
            MessageContext = new() { ["probe"] = "first-row" },
        };
        var second = new SchemataJobExecution {
            Uid = Guid.NewGuid(), JobKey = "jobs.context", State = ExecutionState.Pending,
            StartTime = DateTime.UtcNow.AddMinutes(-2),
            MessageContext = new() { ["probe"] = "second-row" },
        };

        var executions = CreateExecutionsRepository([first, second]);

        var registry = new DefaultScheduledJobRegistry();
        registry.Register<ObservingJob>("jobs.context");

        var advisorRecords = new ConcurrentDictionary<Guid, (AdviceContext Context, ScopedProbe Probe, string? Value)>();
        var jobRecords     = new ConcurrentDictionary<Guid, (AdviceContext Context, ScopedProbe Probe, string? Value)>();
        var observed       = new ConcurrentDictionary<Guid, string?>();

        var advisor = new Mock<IJobExecutionAdvisor>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<JobContext>(), It.IsAny<CancellationToken>()))
               .Callback<AdviceContext, JobContext, CancellationToken>((ctx, jobCtx, _) => {
                   var probe = ctx.ServiceProvider.GetRequiredService<ScopedProbe>();
                   advisorRecords[jobCtx.ExecutionUid!.Value] = (ctx, probe, probe.Value);
               })
               .ReturnsAsync(AdviseResult.Continue);

        await using var services = new ServiceCollection()
            .AddScoped(typeof(IResourceMutation<>), typeof(ResourceMutation<>))
            .AddScoped<ScopedProbe>()
            .AddScoped<IMessageContextPropagator, ScopedProbePropagator>()
            .AddSingleton(observed)
            .AddScoped<IJobLifecycleObserver, ObservingLifecycle>()
            .AddSingleton(jobRecords)
            .AddTransient<ObservingJob>()
            .AddSingleton(executions.Object)
            .AddSingleton<IScheduledJobRegistry>(registry)
            .AddSingleton<IJobExecutionAdvisor>(advisor.Object)
            .AddSingleton<IRepository<SchemataJob>>(EmptyJobRepository())
            .AddSchemataScheduling()
            .AddSchemataSchedulingRepositoryStore()
            .BuildServiceProvider();

        await new JobExecutionDispatcher<SchemataJob, SchemataJobExecution>(services).DispatchPendingAsync(CancellationToken.None);

        Assert.Equal(2, advisorRecords.Count);
        Assert.Equal(2, jobRecords.Count);

        var a1 = advisorRecords[first.Uid];
        var j1 = jobRecords[first.Uid];
        Assert.Same(a1.Context, j1.Context);
        Assert.Same(a1.Probe, j1.Probe);
        Assert.Equal("first-row", a1.Value);
        Assert.Equal("first-row", j1.Value);
        Assert.NotSame(services, a1.Context.ServiceProvider);

        var a2 = advisorRecords[second.Uid];
        var j2 = jobRecords[second.Uid];
        Assert.Same(a2.Context, j2.Context);
        Assert.Same(a2.Probe, j2.Probe);
        Assert.Equal("second-row", a2.Value);
        Assert.Equal("second-row", j2.Value);

        Assert.NotSame(a1.Context, a2.Context);
        Assert.NotSame(a1.Context.ServiceProvider, a2.Context.ServiceProvider);
        Assert.NotSame(a1.Probe, a2.Probe);
        Assert.Equal("first-row", observed[first.Uid]);
        Assert.Equal("second-row", observed[second.Uid]);
    }

    [Fact]
    public async Task Restoration_Failure_Settles_Failed_Once_Without_Entering_Advisor_Or_Job_Body() {
        var row = new SchemataJobExecution {
            Uid = Guid.NewGuid(), JobKey = "jobs.context", State = ExecutionState.Pending,
            StartTime = DateTime.UtcNow.AddMinutes(-1),
            MessageContext = new() { ["probe"] = "boom" },
        };
        var settleAttempts = 0;
        var executions = CreateExecutionsRepository([row], onUpdate: updated => {
            if (updated.State == ExecutionState.Failed) Interlocked.Increment(ref settleAttempts);
        });

        var registry = new DefaultScheduledJobRegistry();
        registry.Register<ObservingJob>("jobs.context");
        var jobRecords = new ConcurrentDictionary<Guid, (AdviceContext Context, ScopedProbe Probe, string? Value)>();
        var advisorCalls = 0;
        var advisor = new Mock<IJobExecutionAdvisor>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<JobContext>(), It.IsAny<CancellationToken>()))
               .Callback(() => Interlocked.Increment(ref advisorCalls))
               .ReturnsAsync(AdviseResult.Continue);

        await using var services = new ServiceCollection()
            .AddScoped(typeof(IResourceMutation<>), typeof(ResourceMutation<>))
            .AddScoped<ScopedProbe>()
            .AddScoped<IMessageContextPropagator, ScopedProbePropagator>()
            .AddSingleton<IMessageExecutionScopeFactory>(sp => new BodyScopeFactory(
                sp.GetRequiredService<IServiceScopeFactory>(), () => row.State == ExecutionState.Running))
            .AddSingleton<IMessageExecutionScopeRunner>(sp => new MessageExecutionScopeRunner(
                new MessageExecutionScopeFactory(sp.GetRequiredService<IServiceScopeFactory>())))
            .AddSingleton(jobRecords)
            .AddTransient<ObservingJob>()
            .AddSingleton(executions.Object)
            .AddSingleton<IScheduledJobRegistry>(registry)
            .AddSingleton<IJobExecutionAdvisor>(advisor.Object)
            .AddSingleton<IRepository<SchemataJob>>(EmptyJobRepository())
            .AddSchemataScheduling()
            .AddSchemataSchedulingRepositoryStore()
            .BuildServiceProvider();

        await new JobExecutionDispatcher<SchemataJob, SchemataJobExecution>(services).DispatchPendingAsync(CancellationToken.None);

        Assert.Equal(0, advisorCalls);
        Assert.Empty(jobRecords);
        Assert.Equal(ExecutionState.Failed, row.State);
        Assert.Equal("row restore rejected", row.RecentError);
        Assert.Equal(1, settleAttempts);
    }

    private static Mock<IRepository<SchemataJobExecution>> CreateExecutionsRepository(
        SchemataJobExecution[]        rows,
        Action<SchemataJobExecution>? onUpdate = null
    ) {
        var executions = new Mock<IRepository<SchemataJobExecution>>();
        executions.Setup(r => r.ListAsync(
                             It.IsAny<Func<IQueryable<SchemataJobExecution>, IQueryable<SchemataJobExecution>>>(),
                             It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<SchemataJobExecution>, IQueryable<SchemataJobExecution>> query,
                            CancellationToken _, QueryOptions _) => ToAsync(query(rows.AsQueryable())));
        executions.MatchRows(() => rows);
        executions.Setup(r => r.UpdateAsync(It.IsAny<SchemataJobExecution>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()))
                  .Callback<SchemataJobExecution, CancellationToken, MutationOptions>((updated, _, _) => onUpdate?.Invoke(updated))
                  .ReturnsAsync(MutationResult.Applied);
        executions.Setup(r => r.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        executions.Setup(r => r.Begin()).Returns(CommittingUnit);
        return executions;
    }

    private static IRepository<SchemataJob> EmptyJobRepository() {
        var repository = new Mock<IRepository<SchemataJob>>();
        repository.Setup(r => r.FirstOrDefaultAsync(
                              It.IsAny<Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(ValueTask.FromResult<SchemataJob?>(null));
        return repository.Object;
    }

    private static IUnitOfWork CommittingUnit() {
        var unit = new Mock<IUnitOfWork>(MockBehavior.Strict);
        unit.Setup(u => u.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        unit.Setup(u => u.DisposeAsync()).Returns(ValueTask.CompletedTask);
        return unit.Object;
    }

    private static async IAsyncEnumerable<SchemataJobExecution> ToAsync(IEnumerable<SchemataJobExecution> rows) {
        foreach (var row in rows) {
            yield return row;
            await Task.CompletedTask;
        }
    }

    private sealed class ScopedProbe
    {
        public string? Value { get; set; }
        public bool RejectRestore { get; set; }
    }

    private sealed class ScopedProbePropagator(ScopedProbe probe) : IMessageContextPropagator
    {
        public void Capture(IDictionary<string, string?> items, IServiceProvider source) {
            items["probe"] = probe.Value;
        }

        public ValueTask RestoreAsync(IReadOnlyDictionary<string, string?> items, IServiceProvider target, CancellationToken ct = default) {
            if (probe.RejectRestore) {
                return ValueTask.FromException(new InvalidOperationException("row restore rejected"));
            }
            if (items.TryGetValue("probe", out var value)) {
                target.GetRequiredService<ScopedProbe>().Value = value;
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class BodyScopeFactory(IServiceScopeFactory scopes, Func<bool> claimed) : IMessageExecutionScopeFactory
    {
        public ValueTask<MessageExecutionScope> CreateAsync(MessageContext? context, CancellationToken ct = default) {
            ct.ThrowIfCancellationRequested();
            var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ScopedProbe>().RejectRestore = claimed();
            return ValueTask.FromResult(new MessageExecutionScope(scope));
        }

        public MessageContext BindToCurrentScope(IServiceProvider scope, MessageContext saved) => saved;
    }

    private sealed class ObservingLifecycle(ScopedProbe probe, ConcurrentDictionary<Guid, string?> observations) : IJobLifecycleObserver
    {
        private readonly string? _value = probe.Value;

        public Task OnScheduledAsync(SchemataJob job, CancellationToken ct) => Task.CompletedTask;
        public Task OnUnscheduledAsync(SchemataJob job, CancellationToken ct) => Task.CompletedTask;
        public Task OnTriggeredAsync(SchemataJob job, JobContext context, CancellationToken ct) => Task.CompletedTask;
        public Task OnFailedAsync(SchemataJob job, JobContext context, Exception exception, CancellationToken ct) => Task.CompletedTask;

        public Task OnSucceededAsync(SchemataJob job, JobContext context, CancellationToken ct) {
            observations[context.ExecutionUid!.Value] = _value;
            return Task.CompletedTask;
        }
    }

    private sealed class ObservingJob(
        ScopedProbe                                                                      probe,
        ConcurrentDictionary<Guid, (AdviceContext Context, ScopedProbe Probe, string? Value)> records
    ) : IScheduledJob
    {
        public Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
            records[context.ExecutionUid!.Value] = (parent, probe, probe.Value);
            return Task.CompletedTask;
        }
    }
}
