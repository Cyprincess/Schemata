using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Entity.Repository;
using Schemata.Flow.Scheduling.Features;
using Schemata.Flow.Scheduling.Runtime;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Flow.Scheduling.Integration.Tests;

public sealed class FlowSchedulingFeatureShould
{
    [Fact]
    public async Task Create_Cycle_Timer_Preserves_Cron_And_Correlated_Payload() {
        var scheduler   = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>(MockBehavior.Strict);
        var participant = new Mock<IScheduleTransaction<SchemataJob, SchemataJobExecution, IUnitOfWork>>(MockBehavior.Strict);
        var unitOfWork  = Mock.Of<IUnitOfWork>();
        SchemataJob?                          scheduled        = null;
        IReadOnlyDictionary<string, string?>? variables        = null;
        bool                                  replaceVariables = false;
        IUnitOfWork?                          enlisted         = null;
        participant.Setup(current => current.ScheduleAsync(
                             It.IsAny<SchemataJob>(),
                             It.IsAny<IReadOnlyDictionary<string, string?>?>(),
                             It.IsAny<bool>(),
                             It.IsAny<IUnitOfWork>(),
                             It.IsAny<CancellationToken>()))
                 .Callback<SchemataJob, IReadOnlyDictionary<string, string?>?, bool, IUnitOfWork, CancellationToken>((job, payload, replace, tx, _) => {
                     scheduled        = job;
                     variables        = payload;
                     replaceVariables = replace;
                     enlisted         = tx;
                 })
                 .Returns(Task.CompletedTask);

        await using var services = CreateServices(scheduler, participant);
        var handler = Assert.Single(services.GetServices<IFlowCatchHandler>());

        await handler.ArmAsync(Context(unitOfWork), CancellationToken.None);

        Assert.NotNull(scheduled);
        Assert.NotNull(scheduled.Key);
        Assert.Null(scheduled.Name);
        Assert.Equal(FlowTimerJob<SchemataJob>.JobKey, scheduled.JobKey);
        Assert.Equal(ScheduleType.Cron, scheduled.ScheduleType);
        Assert.Equal("*/5 * * * *", scheduled.CronExpression);
        Assert.True(replaceVariables);
        Assert.Same(unitOfWork, enlisted);
        Assert.NotNull(variables);
        Assert.Equal("processes/p1", variables!["processName"]);
        Assert.Equal("processes/p1/tokens/t1", variables["tokenName"]);
        Assert.Equal("timer", variables["elementName"]);
        var timer = System.Text.Json.JsonSerializer.Deserialize<TimerDefinition>(variables["timerDef"]!, Schemata.Common.SchemataJson.Default);
        Assert.NotNull(timer);
        Assert.Equal(("reminder", TimerType.Cycle, "*/5 * * * *"), (timer.Name, timer.TimerType, timer.TimeExpression));
        participant.Verify(current => current.ScheduleAsync(
                             scheduled,
                             variables,
                             true,
                             unitOfWork,
                             CancellationToken.None), Times.Once);
        participant.VerifyNoOtherCalls();
        scheduler.VerifyNoOtherCalls();
    }

    private static ServiceProvider CreateServices(
        Mock<IScheduler<SchemataJob, SchemataJobExecution>>                            scheduler,
        Mock<IScheduleTransaction<SchemataJob, SchemataJobExecution, IUnitOfWork>>     participant
    ) {
        var services = new ServiceCollection();
        services.AddSchemataJsonSerializer();
        services.AddSingleton(scheduler.Object);
        services.AddSingleton(participant.Object);
        var registry = new Mock<IScheduledJobRegistry>();
        registry.Setup(r => r.ResolveKey(typeof(FlowTimerJob<SchemataJob>))).Returns(FlowTimerJob<SchemataJob>.JobKey);
        services.AddSingleton(registry.Object);
        new SchemataFlowSchedulingFeature<SchemataJob, SchemataJobExecution>().ConfigureServices(
            services, new(), new(), new ConfigurationBuilder().Build(), null!);
        return services.BuildServiceProvider();
    }

    private static FlowTransitionContext Context(IUnitOfWork unitOfWork) {
        var definition = new ProcessDefinition();
        definition.Elements.Add(new FlowEvent {
            Name       = "timer",
            Position   = EventPosition.IntermediateCatch,
            Definition = new TimerDefinition { Name = "reminder", TimerType = TimerType.Cycle, TimeExpression = "*/5 * * * *" },
        });

        return new() {
            UnitOfWork = unitOfWork,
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
