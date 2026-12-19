using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions;
using Schemata.Flow.Scheduling.Handlers;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Messaging.Skeleton;
using Schemata.Scheduling.Skeleton.Commands;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;
using SystemTask = System.Threading.Tasks.Task;
using Schemata.Entity.Repository;

namespace Schemata.Flow.Tests;

public class FlowTimerObserverShould
{
    [Fact]
    public async SystemTask MultipleTimersOneInstance_DistinctJobNames() {
        var scheduled = new List<string>();
        var variables = new Dictionary<string, IReadOnlyDictionary<string, string?>?>();
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>();
        scheduler
           .Setup(s => s.ScheduleAsync(It.IsAny<SchemataJob>(), It.IsAny<IReadOnlyDictionary<string, string?>?>(),
                                       It.IsAny<CancellationToken>()))
           .Callback<SchemataJob, IReadOnlyDictionary<string, string?>?,
                CancellationToken>((job, vars, _) => {
                    scheduled.Add(job.Key!);
                    variables[job.Key!] = vars;
                })
           .Returns(SystemTask.CompletedTask);
        scheduler.Setup(s => s.UnscheduleAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                 .Returns(SystemTask.CompletedTask);

        var services = new ServiceCollection();
        services.AddSchemataJsonSerializer();
        services.AddSingleton(scheduler.Object);
        services.AddSingleton(Dispatcher(scheduler.Object));
        services.AddSingleton<IScheduledJobRegistry, DefaultScheduledJobRegistry>();
        var provider = services.BuildServiceProvider();
        var handler = new FlowTimerCatchHandler<SchemataJob, SchemataJobExecution>(provider);

        var definition = new ProcessDefinition();
        definition.Elements.Add(new FlowEvent {
            Name       = "timer-a",
            Position   = EventPosition.IntermediateCatch,
            Definition = new TimerDefinition { TimerType = TimerType.Duration, TimeExpression = "PT1H", Name = "t" },
        });
        definition.Elements.Add(new FlowEvent {
            Name       = "timer-b",
            Position   = EventPosition.IntermediateCatch,
            Definition = new TimerDefinition { TimerType = TimerType.Duration, TimeExpression = "PT2H", Name = "t" },
        });

        var process = new SchemataProcess { CanonicalName = "processes/p1" };

        await handler.ArmAsync(Context(process, definition, "timer-a"));
        await handler.ArmAsync(Context(process, definition, "timer-b"));

        Assert.Equal(2, scheduled.Count);
        Assert.Equal(2, scheduled.Distinct().Count());
        Assert.Equal(new[] { "timer-a", "timer-b" },
            scheduled.Select(key => variables[key]!["elementName"]));
        Assert.All(scheduled, key => Assert.Equal("processes/p1/tokens/t1", variables[key]!["tokenName"]));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async SystemTask Keeps_Independent_Slots_For_Same_Leaf_And_Delimiter_Collisions() {
        var slots = new Dictionary<string, SchemataJob>();
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>();
        scheduler.Setup(s => s.ScheduleAsync(It.IsAny<SchemataJob>(), It.IsAny<IReadOnlyDictionary<string, string?>?>(),
                It.IsAny<CancellationToken>()))
            .Callback<SchemataJob, IReadOnlyDictionary<string, string?>?, CancellationToken>((job, _, _) => slots[job.Key!] = job)
            .Returns(SystemTask.CompletedTask);
        using var services = new ServiceCollection().AddSchemataJsonSerializer().AddSingleton(scheduler.Object).AddSingleton(Dispatcher(scheduler.Object))
            .AddSingleton<IScheduledJobRegistry, DefaultScheduledJobRegistry>().BuildServiceProvider();
        var handler = new FlowTimerCatchHandler<SchemataJob, SchemataJobExecution>(services);

        await ArmAsync("parents/one/processes/a-b", "c");
        await ArmAsync("parents/one/processes/a", "b-c");
        await ArmAsync("parents/two/processes/a-b", "c");

        Assert.Equal(new[] { "parents/one/processes/a", "parents/one/processes/a-b", "parents/two/processes/a-b" },
            slots.Values.Select(job => job.Subject).OrderBy(name => name, StringComparer.Ordinal));
        var original = Assert.Single(slots, slot => slot.Value.Subject == "parents/one/processes/a-b").Key;
        await ArmAsync("parents/one/processes/a-b", "c");
        Assert.Equal(original, Assert.Single(slots, slot => slot.Value.Subject == "parents/one/processes/a-b").Key);

        ValueTask ArmAsync(string process, string element) {
            var definition = new ProcessDefinition();
            definition.Elements.Add(new FlowEvent {
                Name = element, Position = EventPosition.IntermediateCatch,
                Definition = new TimerDefinition { TimerType = TimerType.Duration, TimeExpression = "PT1H", Name = "t" },
            });
            return handler.ArmAsync(Context(new SchemataProcess { CanonicalName = process }, definition, element));
        }
    }

    [Fact]
    public async SystemTask SchedulesBoundaryTimer_ForHostNestedInSubProcess() {
        var jobs      = new List<SchemataJob>();
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>();
        scheduler
           .Setup(s => s.ScheduleAsync(It.IsAny<SchemataJob>(), It.IsAny<IReadOnlyDictionary<string, string?>?>(),
                                       It.IsAny<CancellationToken>()))
           .Callback<SchemataJob, IReadOnlyDictionary<string, string?>?, CancellationToken>((job, variables, _) => {
               job.Variables = new(variables!);
               jobs.Add(job);
           })
           .Returns(SystemTask.CompletedTask);

        var services = new ServiceCollection().AddSchemataJsonSerializer().AddSingleton(scheduler.Object)
                                              .AddSingleton(Dispatcher(scheduler.Object))
                                              .AddSingleton<IScheduledJobRegistry, DefaultScheduledJobRegistry>()
                                              .BuildServiceProvider();
        var handler = new FlowTimerCatchHandler<SchemataJob, SchemataJobExecution>(services);

        var host = new UserTask { Name = "review" };
        var boundary = new FlowEvent {
            Name       = "review-timeout",
            Position   = EventPosition.Boundary,
            AttachedTo = host,
            Definition = new TimerDefinition { Name = "timeout", TimerType = TimerType.Duration, TimeExpression = "PT1H" },
        };
        var nested = new EmbeddedSubProcess { Name = "subprocess" };
        nested.Children.Add(host);
        nested.Children.Add(boundary);
        var definition = new ProcessDefinition();
        definition.Elements.Add(nested);
        var process = new SchemataProcess { CanonicalName = "processes/p1" };

        await handler.ArmAsync(Context(process, definition, null, "review"));

        var scheduled = Assert.Single(jobs);
        Assert.Equal("review-timeout", scheduled.Variables!["elementName"]);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async SystemTask ArmsOutgoingTimerCatch_WhenTokenWaitsAtEventGateway(bool embedded) {
        var scheduled = new List<SchemataJob>();
        var variables = new Dictionary<string, IReadOnlyDictionary<string, string?>?>();
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>();
        scheduler
           .Setup(s => s.ScheduleAsync(It.IsAny<SchemataJob>(), It.IsAny<IReadOnlyDictionary<string, string?>?>(),
                                       It.IsAny<CancellationToken>()))
           .Callback<SchemataJob, IReadOnlyDictionary<string, string?>?, CancellationToken>((job, vars, _) => {
                scheduled.Add(job);
                variables[job.Key!] = vars;
            })
           .Returns(SystemTask.CompletedTask);

        var services = new ServiceCollection().AddSchemataJsonSerializer().AddSingleton(scheduler.Object)
                                              .AddSingleton(Dispatcher(scheduler.Object))
                                              .AddSingleton<IScheduledJobRegistry, DefaultScheduledJobRegistry>()
                                              .BuildServiceProvider();
        var handler = new FlowTimerCatchHandler<SchemataJob, SchemataJobExecution>(services);

        var gateway = new EventBasedGateway { Name = "wait-gw" };
        var timer = new FlowEvent {
            Name       = "review-deadline",
            Position   = EventPosition.IntermediateCatch,
            Definition = new TimerDefinition { Name = "t", TimerType = TimerType.Duration, TimeExpression = "PT1H" },
        };
        var message = new FlowEvent { Name = "reviewed", Position = EventPosition.IntermediateCatch };
        var definition = new ProcessDefinition();
        if (embedded) {
            var subprocess = new EmbeddedSubProcess { Name = "embedded" };
            subprocess.Children.Add(gateway);
            subprocess.Children.Add(timer);
            subprocess.Children.Add(message);
            subprocess.ChildFlows.Add(new() { Source = gateway, Target = timer });
            subprocess.ChildFlows.Add(new() { Source = gateway, Target = message });
            definition.Elements.Add(subprocess);
        } else {
            definition.Elements.Add(gateway);
            definition.Elements.Add(timer);
            definition.Elements.Add(message);
            definition.Flows.Add(new() { Source = gateway, Target = timer });
            definition.Flows.Add(new() { Source = gateway, Target = message });
        }

        var process = new SchemataProcess { CanonicalName = "processes/p1" };

        await handler.ArmAsync(Context(process, definition, "wait-gw"));

        var job = Assert.Single(scheduled);
        Assert.NotNull(job.Key);
        Assert.Equal("processes/p1/tokens/t1", variables[job.Key!]!["tokenName"]);
    }

    [Fact]
    public async SystemTask UnschedulesOutgoingTimerCatch_WhenTokenLeavesEventGateway() {
        var unscheduled = new List<string>();
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>();
        scheduler.Setup(s => s.UnscheduleAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                 .Callback<string, CancellationToken>((name, _) => unscheduled.Add(name))
                 .Returns(SystemTask.CompletedTask);

        var jobs = new Mock<Schemata.Entity.Repository.IRepository<SchemataJob>>();
        jobs.Setup(r => r.FirstOrDefaultAsync(
                It.IsAny<Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .ReturnsAsync((Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>> query, CancellationToken _, QueryOptions _) =>
                 query(new[] { new SchemataJob {
                     Key          = "flow-A5587D2B1235FF12150A8ADF5E511D473DA96F88D5BEE4E11237BA603663D0AC",
                     CanonicalName = "jobs/review-deadline",
                 } }.AsQueryable()).FirstOrDefault());

        var services = new ServiceCollection().AddSchemataJsonSerializer().AddSingleton(scheduler.Object)
                                              .AddSingleton(jobs.Object)
                                              .AddSingleton(Dispatcher(scheduler.Object))
                                              .AddSingleton<IScheduledJobRegistry, DefaultScheduledJobRegistry>()
                                              .BuildServiceProvider();
        var handler = new FlowTimerCatchHandler<SchemataJob, SchemataJobExecution>(services);

        var gateway = new EventBasedGateway { Name = "wait-gw" };
        var timer = new FlowEvent {
            Name       = "review-deadline",
            Position   = EventPosition.IntermediateCatch,
            Definition = new TimerDefinition { Name = "t", TimerType = TimerType.Duration, TimeExpression = "PT1H" },
        };
        var definition = new ProcessDefinition();
        definition.Elements.Add(gateway);
        definition.Elements.Add(timer);
        definition.Flows.Add(new() { Source = gateway, Target = timer });

        var process = new SchemataProcess { CanonicalName = "processes/p1" };

        await handler.ArmAsync(Context(process, definition, "reviewed", previousWaitingAtName: "wait-gw"));

        Assert.Equal(["jobs/review-deadline"], unscheduled);
    }


    [Fact]
    public async SystemTask NonTimerTransition_WithoutScheduler_PassesThrough() {
        var provider = new ServiceCollection().BuildServiceProvider();
        var handler  = new FlowTimerCatchHandler<SchemataJob, SchemataJobExecution>(provider);

        var definition = new ProcessDefinition();
        definition.Elements.Add(new FlowEvent { Name = "catch-msg", Position = EventPosition.IntermediateCatch });

        var process = new SchemataProcess { CanonicalName = "processes/p1" };

        // A transition touching no timer catch must not reach the scheduler, so its absence is fine.
        var exception = await Record.ExceptionAsync(
            async () => await handler.ArmAsync(Context(process, definition, "catch-msg")));

        Assert.Null(exception);
    }

    [Fact]
    public async SystemTask UnschedulesBoundaryTimer_WhenActiveHostIsTerminated() {
        var unscheduled = new List<string>();
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>();
        scheduler.Setup(s => s.UnscheduleAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                 .Callback<string, CancellationToken>((name, _) => unscheduled.Add(name))
                 .Returns(SystemTask.CompletedTask);

        var jobs = new Mock<Schemata.Entity.Repository.IRepository<SchemataJob>>();
        jobs.Setup(r => r.FirstOrDefaultAsync(
                It.IsAny<Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .ReturnsAsync((Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>> query, CancellationToken _, QueryOptions _) =>
                 query(new[] { new SchemataJob {
                     Key           = "flow-A8E544AD2CD39EB9F9D430F9AD3A225F4917F11E271BCAB16B698D79C3E6C390",
                     CanonicalName = "jobs/boundary",
                 } }.AsQueryable()).FirstOrDefault());

        var services = new ServiceCollection().AddSchemataJsonSerializer().AddSingleton(scheduler.Object)
                                              .AddSingleton(jobs.Object)
                                              .AddSingleton(Dispatcher(scheduler.Object))
                                              .AddSingleton<IScheduledJobRegistry, DefaultScheduledJobRegistry>()
                                              .BuildServiceProvider();
        var handler = new FlowTimerCatchHandler<SchemataJob, SchemataJobExecution>(services);

        var host = new UserTask { Name = "host" };
        var boundary = new FlowEvent {
            Name       = "boundary",
            Position   = EventPosition.Boundary,
            AttachedTo = host,
            Definition = new TimerDefinition { Name = "t", TimerType = TimerType.Duration, TimeExpression = "PT1H" },
        };
        var definition = new ProcessDefinition();
        definition.Elements.Add(host);
        definition.Elements.Add(boundary);

        var process = new SchemataProcess { CanonicalName = "processes/p1" };

        // Termination keeps the token on its host element but leaves the Active state.
        await handler.ArmAsync(Context(process, definition, null, stateName: "host", previousStateName: "host",
                                       status: "Cancelled"));

        Assert.Equal(["jobs/boundary"], unscheduled);
    }

    [Fact]
    public async SystemTask KeepsBoundaryTimer_WhenHostRemainsActive() {
        var unscheduled = new List<string>();
        var scheduler   = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>();
        scheduler.Setup(s => s.ScheduleAsync(It.IsAny<SchemataJob>(), It.IsAny<IReadOnlyDictionary<string, string?>?>(),
                                             It.IsAny<CancellationToken>()))
                 .Returns(SystemTask.CompletedTask);
        scheduler.Setup(s => s.UnscheduleAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                 .Callback<string, CancellationToken>((name, _) => unscheduled.Add(name))
                 .Returns(SystemTask.CompletedTask);

        var services = new ServiceCollection().AddSchemataJsonSerializer().AddSingleton(scheduler.Object)
                                              .AddSingleton(Dispatcher(scheduler.Object))
                                              .AddSingleton<IScheduledJobRegistry, DefaultScheduledJobRegistry>()
                                              .BuildServiceProvider();
        var handler = new FlowTimerCatchHandler<SchemataJob, SchemataJobExecution>(services);

        var host = new UserTask { Name = "host" };
        var boundary = new FlowEvent {
            Name       = "boundary",
            Position   = EventPosition.Boundary,
            AttachedTo = host,
            Definition = new TimerDefinition { Name = "t", TimerType = TimerType.Duration, TimeExpression = "PT1H" },
        };
        var definition = new ProcessDefinition();
        definition.Elements.Add(host);
        definition.Elements.Add(boundary);

        var process = new SchemataProcess { CanonicalName = "processes/p1" };

        await handler.ArmAsync(Context(process, definition, null, stateName: "host", previousStateName: "host"));

        Assert.Empty(unscheduled);
    }

    private static IRequestDispatcher Dispatcher(IScheduler<SchemataJob, SchemataJobExecution> scheduler) {
        var dispatcher = new Mock<IRequestDispatcher>();
        dispatcher.Setup(d => d.SendAsync<ScheduleJobRequest<SchemataJob>, Unit>(
                       It.IsAny<ScheduleJobRequest<SchemataJob>>(), It.IsAny<CancellationToken>()))
                  .Returns(async (ScheduleJobRequest<SchemataJob> request, CancellationToken ct) => {
                       await scheduler.ScheduleAsync(request.Job, request.Variables, ct);
                       return Unit.Value;
                   });
        dispatcher.Setup(d => d.SendAsync<UnscheduleJobRequest, Unit>(
                       It.IsAny<UnscheduleJobRequest>(), It.IsAny<CancellationToken>()))
                  .Returns(async (UnscheduleJobRequest request, CancellationToken ct) => {
                       await scheduler.UnscheduleAsync(request.JobCanonicalName, ct);
                       return Unit.Value;
                   });
        return dispatcher.Object;
    }

    private static FlowTransitionContext Context(
        SchemataProcess   process,
        ProcessDefinition definition,
        string?           waitingAtName,
        string?           stateName             = null,
        string?           previousWaitingAtName = null,
        string?           previousStateName     = null,
        string?           status                = null
    ) {
        var token = new TokenSnapshot {
            CanonicalName = $"{process.CanonicalName}/tokens/t1",
            ScopeName     = string.Empty,
            StateName     = stateName ?? waitingAtName ?? "post-wait",
            WaitingAtName = waitingAtName,
            Status        = status ?? (waitingAtName is null ? "Active" : "Waiting"),
        };

        return new() {
            UnitOfWork = Mock.Of<IUnitOfWork>(),
            Definition = definition,
            Snapshot = new() {
                Process = process,
                Tokens  = [],
                Transitions = previousStateName is null
                    ? []
                    : [new SchemataProcessTransition { Token = token.CanonicalName, Previous = previousStateName }],
            },
            Token                 = token,
            PreviousWaitingAtName = previousWaitingAtName,
        };
    }
}
