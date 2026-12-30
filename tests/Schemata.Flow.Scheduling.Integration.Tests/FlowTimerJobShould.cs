using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Flow.Scheduling.Integration.Tests.Fixtures;
using Schemata.Flow.Scheduling.Runtime;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Flow.Scheduling.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class FlowTimerJobShould(TimerBridgeFixture fixture) : IClassFixture<TimerBridgeFixture>
{
    [Fact]
    public async Task Current_Registration_Cannot_Fire_A_Different_Catch_With_The_Same_Timer() {
        using var scope = fixture.CreateScope();
        var services = scope.ServiceProvider;
        var registry = services.GetRequiredService<IProcessRegistry>();
        await registry.RegisterAsync<IdenticalCompetingTimerProcess>(FlowConstants.Engines.Bpmn);
        var process = await services.GetRequiredService<FlowRunner>().StartAsync(nameof(IdenticalCompetingTimerProcess));
        var name = Assert.IsType<string>(process.CanonicalName);
        var rows = await services.GetRequiredService<IRepository<SchemataJob>>()
            .ListAsync(q => q.Where(job => job.Subject == name)).ToListAsync();
        var original = Assert.Single(rows, job => job.Variables!["elementName"] == "timer-a");
        var sibling = Assert.Single(rows, job => job.Variables!["elementName"] == "timer-b");
        var variables = Assert.IsType<Dictionary<string, string?>>(original.Variables);
        Assert.Equal(variables["timerDef"], sibling.Variables!["timerDef"]);
        var executions = services.GetRequiredService<IRepository<SchemataJobExecution>>();
        var pending = await executions.ListAsync(q => q.Where(e => e.State == ExecutionState.Pending
            && (e.Job == original.CanonicalName || e.Job == sibling.CanonicalName))).ToListAsync();
        var firing = Assert.Single(pending, e => e.Job == original.CanonicalName);
        Assert.NotNull(firing.OccurrenceTime);

        var tokens = services.GetRequiredService<IRepository<SchemataProcessToken>>();
        var token = Assert.Single(await tokens.ListAsync(q => q.Where(t => t.Process == name)).ToListAsync());
        token.WaitingAtName = "timer-b";
        await tokens.UpdateAsync(token);
        await tokens.CommitAsync();
        var before = await ReadAsync();

        var timer = new FlowTimerJob<SchemataJob>();
        var stale = await Assert.ThrowsAsync<FailedPreconditionException>(() => timer.ExecuteAsync(new JobContext {
            Job = original.CanonicalName,
            Variables = variables,
            Execution = new() {
                Uid = firing.Uid, OccurrenceTime = firing.OccurrenceTime, ScheduleVersion = firing.ScheduleVersion,
            },
        }, new AdviceContext(services), CancellationToken.None));

        var detail = Assert.Single(stale.Details!.OfType<ErrorInfoDetail>());
        Assert.Equal(FlowResources.FLOW_TIMER_STALE_FIRING, detail.Reason);
        Assert.Equal("timer-a", detail.Metadata?["element"]);
        var after = await ReadAsync();
        Assert.Equal("timer-b", after.WaitingAt);
        Assert.Equal(before.Transitions, after.Transitions);
        Assert.Equal(pending.Select(e => e.Uid).Order(), after.Pending);

        async Task<(string? WaitingAt, Guid[] Transitions, Guid[] Pending)> ReadAsync() {
            using var reader = fixture.CreateScope();
            var provider = reader.ServiceProvider;
            var current = Assert.Single(await provider.GetRequiredService<IRepository<SchemataProcessToken>>()
                .ListAsync(q => q.Where(t => t.Process == name)).ToListAsync());
            var transitions = await provider.GetRequiredService<IRepository<SchemataProcessTransition>>()
                .ListAsync(q => q.Where(t => t.Process == name)).ToListAsync();
            var work = await provider.GetRequiredService<IRepository<SchemataJobExecution>>()
                .ListAsync(q => q.Where(e => e.State == ExecutionState.Pending
                    && (e.Job == original.CanonicalName || e.Job == sibling.CanonicalName))).ToListAsync();
            return (current.WaitingAtName, transitions.Select(t => t.Uid).Order().ToArray(), work.Select(e => e.Uid).Order().ToArray());
        }
    }

    [Theory]
    [InlineData("tokenName")]
    [InlineData("elementName")]
    [InlineData("timerDef")]
    [InlineData("scheduleVersion")]
    public async Task Firing_With_One_Altered_Binding_Field_Leaves_Both_Timers_Waiting(string field) {
        using var scope = fixture.CreateScope();
        var services = scope.ServiceProvider;
        var process = await services.GetRequiredService<FlowRunner>().StartAsync(nameof(ParallelTimerProcess));
        var processName = Assert.IsType<string>(process.CanonicalName);
        var jobs = services.GetRequiredService<IRepository<SchemataJob>>();
        var rows = await jobs.ListAsync(q => q.Where(job => job.Subject == processName)).ToListAsync();
        var job = Assert.Single(rows, row => row.Variables!["elementName"] == "timer-a");
        var sibling = Assert.Single(rows, row => row.Variables!["elementName"] == "timer-b");
        var executions = services.GetRequiredService<IRepository<SchemataJobExecution>>();
        var occurrence = await executions.FirstOrDefaultAsync(q => q.Where(execution => execution.Job == job.CanonicalName
                                                                           && execution.State == ExecutionState.Pending));
        Assert.NotNull(occurrence?.OccurrenceTime);
        var altered = new Dictionary<string, string?>(job.Variables!);
        if (field != "scheduleVersion") altered[field] = sibling.Variables![field];
        var context = new JobContext {
            Job = job.CanonicalName,
            Variables = altered,
            Execution = new() {
                Uid = occurrence!.Uid,
                OccurrenceTime = occurrence.OccurrenceTime,
                ScheduleVersion = field == "scheduleVersion" ? Guid.NewGuid() : occurrence.ScheduleVersion,
            },
        };
        var transitions = services.GetRequiredService<IRepository<SchemataProcessTransition>>();
        var before = await transitions.ListAsync(q => q.Where(row => row.Process == processName)).ToListAsync();
        var timer = new FlowTimerJob<SchemataJob>();

        var stale = await Assert.ThrowsAsync<FailedPreconditionException>(
            () => timer.ExecuteAsync(context, new AdviceContext(services), CancellationToken.None));

        Assert.Equal(FlowResources.FLOW_TIMER_STALE_FIRING, Assert.Single(stale.Details!.OfType<ErrorInfoDetail>()).Reason);
        using var reader = fixture.CreateScope();
        var after = await reader.ServiceProvider.GetRequiredService<IRepository<SchemataProcessTransition>>()
            .ListAsync(q => q.Where(row => row.Process == processName)).ToListAsync();
        Assert.Empty(after.Select(row => row.Uid).Except(before.Select(row => row.Uid)));
        var tokens = await reader.ServiceProvider.GetRequiredService<IRepository<SchemataProcessToken>>()
            .ListAsync(q => q.Where(row => row.Process == processName)).ToListAsync();
        Assert.Equal(["timer-a", "timer-b"], tokens.Select(token => token.WaitingAtName).Order());
        var pending = await reader.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>()
            .FirstOrDefaultAsync(q => q.Where(execution => execution.Job == job.CanonicalName && execution.State == ExecutionState.Pending));
        Assert.Equal(occurrence.Uid, pending?.Uid);
    }
}
