using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions;
using Schemata.Flow.Scheduling.Features;
using Schemata.Flow.Scheduling.Runtime;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Dispatch;
using Schemata.Scheduling.Foundation.Commands;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Commands;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Flow.Tests;

public sealed class FlowSchedulingFeatureShould
{
    [Fact]
    public async Task Create_Cycle_Timer_Preserves_Cron_And_Correlated_Payload() {
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>(MockBehavior.Strict);
        SchemataJob?                            scheduled = null;
        IReadOnlyDictionary<string, string?>? variables = null;
        scheduler.Setup(current => current.ScheduleAsync(
                             It.IsAny<SchemataJob>(),
                             It.IsAny<IReadOnlyDictionary<string, string?>?>(),
                             It.IsAny<CancellationToken>()))
                 .Callback<SchemataJob, IReadOnlyDictionary<string, string?>?, CancellationToken>((job, payload, _) => {
                     scheduled = job;
                     variables = payload;
                 })
                 .Returns(Task.CompletedTask);

        await using var services = CreateServices(scheduler);
        var handler = Assert.Single(services.GetServices<IFlowCatchHandler>());

        await handler.ArmAsync(Context(), CancellationToken.None);

        Assert.NotNull(scheduled);
        Assert.Equal("flow-p1-timer-t1", scheduled!.Key);
        Assert.Null(scheduled.Name);
        Assert.Equal(FlowTimerJob<SchemataJob>.JobKey, scheduled.JobKey);
        Assert.Equal(ScheduleType.Cron, scheduled.ScheduleType);
        Assert.Equal("*/5 * * * *", scheduled.CronExpression);
        Assert.NotNull(variables);
        Assert.Equal("processes/p1", variables!["processName"]);
        Assert.Equal("processes/p1/tokens/t1", variables["tokenName"]);
        Assert.NotNull(variables["timerDef"]);
        scheduler.Verify(current => current.ScheduleAsync(
                             scheduled,
                             variables,
                             CancellationToken.None), Times.Once);
        scheduler.VerifyNoOtherCalls();
    }

    private static ServiceProvider CreateServices(Mock<IScheduler<SchemataJob, SchemataJobExecution>> scheduler) {
        var services = new ServiceCollection();
        services.AddSingleton(scheduler.Object);
        var dispatcher = new Mock<IRequestDispatcher>();
        dispatcher.Setup(d => d.SendAsync<ScheduleJobRequest<SchemataJob>, SchemataJob>(
                       It.IsAny<ScheduleJobRequest<SchemataJob>>(), It.IsAny<CancellationToken>()))
                  .Returns(async (ScheduleJobRequest<SchemataJob> request, CancellationToken ct) => {
                       await scheduler.Object.ScheduleAsync(request.Job, request.Variables is null ? null : global::System.Linq.Enumerable.ToDictionary(request.Variables, pair => pair.Key, pair => pair.Value, global::System.StringComparer.Ordinal), ct);
                       return request.Job;
                   });
        services.AddSingleton(dispatcher.Object);
        services.AddSingleton<IScheduledJobRegistry, DefaultScheduledJobRegistry>();
        new SchemataFlowSchedulingFeature<SchemataJob, SchemataJobExecution>().ConfigureServices(
            services, new(), new(), new ConfigurationBuilder().Build(), null!);
        return services.BuildServiceProvider();
    }

    private static FlowTransitionContext Context() {
        var definition = new ProcessDefinition();
        definition.Elements.Add(new FlowEvent {
            Name       = "timer",
            Position   = EventPosition.IntermediateCatch,
            Definition = new TimerDefinition { Name = "reminder", TimerType = TimerType.Cycle, TimeExpression = "*/5 * * * *" },
        });

        return new() {
            Definition = definition,
            Snapshot = new() {
                Process     = new() { CanonicalName = "processes/p1" },
                Tokens      = [],
                Transitions = [],
            },
            Token = new() {
                CanonicalName = "processes/p1/tokens/t1",
                ScopeName     = string.Empty,
                StateName     = "timer",
                WaitingAtName = "timer",
                Status        = "Waiting",
            },
        };
    }
}
