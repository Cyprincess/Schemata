using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Flow.Scheduling.Handlers;
using Schemata.Flow.Scheduling.Runtime;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Flow.Scheduling.Tests;

public sealed class FlowTimerCatchHandlerShould
{
    [Fact]
    public async Task Enlist_Timer_For_The_Process_And_Replace_Its_Binding() {
        var unitOfWork = Mock.Of<IUnitOfWork>();
        var participant = new Mock<IScheduleTransaction<SchemataJob, SchemataJobExecution, IUnitOfWork>>(MockBehavior.Strict);
        participant.Setup(value => value.ScheduleAsync(
                It.Is<SchemataJob>(job => job.Subject == "processes/owner"),
                It.Is<IReadOnlyDictionary<string, string?>?>(variables => variables != null
                    && variables["elementName"] == "timer" && variables["tokenName"] == "processes/owner/tokens/one"),
                true, unitOfWork, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .Verifiable(Times.Once());
        var registry = new Mock<IScheduledJobRegistry>();
        registry.Setup(r => r.ResolveKey(typeof(FlowTimerJob<SchemataJob>))).Returns(FlowTimerJob<SchemataJob>.JobKey);
        using var services = new ServiceCollection().AddSchemataJsonSerializer().AddSingleton(participant.Object)
            .AddSingleton(Mock.Of<IScheduler<SchemataJob, SchemataJobExecution>>())
            .AddSingleton(registry.Object).BuildServiceProvider();
        var definition = new ProcessDefinition();
        definition.Elements.Add(new FlowEvent {
            Name = "timer", Position = EventPosition.IntermediateCatch,
            Definition = new TimerDefinition { TimerType = TimerType.Duration, TimeExpression = "PT1H", Name = "t" },
        });
        var context = new FlowTransitionContext {
            UnitOfWork = unitOfWork,
            Definition = definition,
            Snapshot = new() { Process = new() { CanonicalName = "processes/owner" }, Tokens = [], Transitions = [] },
            Token = new() { CanonicalName = "processes/owner/tokens/one", ScopeName = string.Empty,
                StateName = "timer", WaitingAtName = "timer", Status = "Waiting" },
        };

        await new FlowTimerCatchHandler<SchemataJob, SchemataJobExecution>(services).ArmAsync(context);

        participant.Verify();
        participant.VerifyNoOtherCalls();
    }
}
