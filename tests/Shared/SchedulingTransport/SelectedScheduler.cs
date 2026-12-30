using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Tests.SchedulingTransport;

internal sealed class SelectedScheduler(string job, string operation, string subject) : IScheduler<SchemataJob, SchemataJobExecution>
{
    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    public Task<SchemataJobExecution> TriggerAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
        Assert.Equal(job, context.Job);
        Assert.Equal("reports/daily", context.Subject);
        return Task.FromResult(new SchemataJobExecution {
            Name = operation, CanonicalName = $"operations/{operation}", Subject = subject,
            State = ExecutionState.Pending,
        });
    }

    public Task<SchemataJobExecution> TriggerAsync<TJobType>(JobContext context, CancellationToken ct)
        where TJobType : class, IScheduledJob => throw new NotSupportedException();
    public Task<SchemataJobExecution> TriggerAsync<TJobType>(JobContext context, AdviceContext parent, CancellationToken ct)
        where TJobType : class, IScheduledJob => throw new NotSupportedException();
    public Task ScheduleAsync(SchemataJob value, CancellationToken ct) => throw new NotSupportedException();
    public Task ScheduleAsync(SchemataJob value, IReadOnlyDictionary<string, string?>? vars, CancellationToken ct) => throw new NotSupportedException();
    public Task ScheduleAsync(SchemataJob value, IReadOnlyDictionary<string, string?>? vars, AdviceContext parent, CancellationToken ct,
                              ScheduleRevision? expected = null) => throw new NotSupportedException();
    public Task RescheduleAsync(SchemataJob value, CancellationToken ct) => throw new NotSupportedException();
    public Task UnscheduleAsync(string value, CancellationToken ct) => throw new NotSupportedException();
    public Task UnscheduleAsync(string value, AdviceContext parent, CancellationToken ct, ScheduleRevision? expected = null) => throw new NotSupportedException();
}
