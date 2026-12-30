using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Scheduling.Handlers;
using Schemata.Flow.Scheduling.Runtime;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;
using SystemTask = System.Threading.Tasks.Task;

namespace Schemata.Flow.Scheduling.Tests;

public class FlowTimerObserverShould
{
    [Fact]
    public async SystemTask MultipleTimersOneInstance_DistinctJobNames() {
        var scheduled   = new List<string>();
        var variables   = new Dictionary<string, IReadOnlyDictionary<string, string?>?>();
        var unitOfWork  = Mock.Of<IUnitOfWork>();
        var participant = CreateParticipant(
            (job, vars, replace, tx) => {
                Assert.True(replace);
                Assert.Same(unitOfWork, tx);
                scheduled.Add(job.Key!);
                variables[job.Key!] = vars;
            },
            (_, _) => { });

        var services = CreateBaseServices(participant);
        var provider = services.BuildServiceProvider();
        var handler  = new FlowTimerCatchHandler<SchemataJob, SchemataJobExecution>(provider);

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

        await handler.ArmAsync(Context(process, definition, "timer-a", unitOfWork: unitOfWork));
        await handler.ArmAsync(Context(process, definition, "timer-b", unitOfWork: unitOfWork));

        Assert.Equal(2, scheduled.Count);
        Assert.Equal(2, scheduled.Distinct().Count());
        Assert.Equal(new[] { "timer-a", "timer-b" },
            scheduled.Select(key => variables[key]!["elementName"]));
        Assert.All(scheduled, key => Assert.Equal("processes/p1/tokens/t1", variables[key]!["tokenName"]));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async SystemTask Keeps_Independent_Slots_For_Same_Leaf_And_Delimiter_Collisions() {
        var slots       = new Dictionary<string, SchemataJob>();
        var unitOfWork  = Mock.Of<IUnitOfWork>();
        var participant = CreateParticipant((job, _, replace, tx) => {
            Assert.True(replace);
            Assert.Same(unitOfWork, tx);
            slots[job.Key!] = job;
        });
        using var services = CreateBaseServices(participant).BuildServiceProvider();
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
            return handler.ArmAsync(Context(new SchemataProcess { CanonicalName = process }, definition, element, unitOfWork: unitOfWork));
        }
    }

    [Fact]
    public async SystemTask SchedulesBoundaryTimer_ForHostNestedInSubProcess() {
        var jobs        = new List<SchemataJob>();
        var unitOfWork  = Mock.Of<IUnitOfWork>();
        var participant = CreateParticipant((job, variables, replace, tx) => {
            Assert.True(replace);
            Assert.Same(unitOfWork, tx);
            job.Variables = new(variables!);
            jobs.Add(job);
        });

        var services = CreateBaseServices(participant).BuildServiceProvider();
        var handler  = new FlowTimerCatchHandler<SchemataJob, SchemataJobExecution>(services);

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

        await handler.ArmAsync(Context(process, definition, null, "review", unitOfWork: unitOfWork));

        var scheduled = Assert.Single(jobs);
        Assert.Equal("review-timeout", scheduled.Variables!["elementName"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async SystemTask ArmsOutgoingTimerCatch_WhenTokenWaitsAtEventGateway(bool embedded) {
        var scheduled   = new List<SchemataJob>();
        var variables   = new Dictionary<string, IReadOnlyDictionary<string, string?>?>();
        var unitOfWork  = Mock.Of<IUnitOfWork>();
        var participant = CreateParticipant((job, vars, replace, tx) => {
            Assert.True(replace);
            Assert.Same(unitOfWork, tx);
            scheduled.Add(job);
            variables[job.Key!] = vars;
        });

        var services = CreateBaseServices(participant).BuildServiceProvider();
        var handler  = new FlowTimerCatchHandler<SchemataJob, SchemataJobExecution>(services);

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

        await handler.ArmAsync(Context(process, definition, "wait-gw", unitOfWork: unitOfWork));

        var job = Assert.Single(scheduled);
        Assert.NotNull(job.Key);
        Assert.Equal("processes/p1/tokens/t1", variables[job.Key!]!["tokenName"]);
    }

    [Fact]
    public async SystemTask UnschedulesOutgoingTimerCatch_WhenTokenLeavesEventGateway() {
        var unscheduled = new List<string>();
        var unitOfWork  = Mock.Of<IUnitOfWork>();
        var participant = CreateParticipant(
            onUnschedule: (name, tx) => {
                Assert.Same(unitOfWork, tx);
                unscheduled.Add(name);
            });

        var jobs = new Mock<IRepository<SchemataJob>>();
        jobs.Setup(r => r.FirstOrDefaultAsync(
                It.IsAny<Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .ReturnsAsync((Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>> query, CancellationToken _, QueryOptions options) => {
                Assert.True(options.IgnoreCache);
                return query(new[] { new SchemataJob {
                    Key           = "flow-A5587D2B1235FF12150A8ADF5E511D473DA96F88D5BEE4E11237BA603663D0AC",
                    CanonicalName = "jobs/review-deadline",
                } }.AsQueryable()).FirstOrDefault();
            });

        var services = CreateBaseServices(participant).AddSingleton(jobs.Object).BuildServiceProvider();
        var handler  = new FlowTimerCatchHandler<SchemataJob, SchemataJobExecution>(services);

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

        await handler.ArmAsync(Context(process, definition, "reviewed", previousWaitingAtName: "wait-gw", unitOfWork: unitOfWork));

        Assert.Equal(["jobs/review-deadline"], unscheduled);
        jobs.Verify(r => r.Join(unitOfWork), Times.Once);
    }

    [Fact]
    public async SystemTask NonTimerTransition_WithoutScheduler_PassesThrough() {
        var provider = new ServiceCollection().BuildServiceProvider();
        var handler  = new FlowTimerCatchHandler<SchemataJob, SchemataJobExecution>(provider);

        var definition = new ProcessDefinition();
        definition.Elements.Add(new FlowEvent { Name = "catch-msg", Position = EventPosition.IntermediateCatch });

        var process = new SchemataProcess { CanonicalName = "processes/p1" };

        await handler.ArmAsync(Context(process, definition, "catch-msg"));
        definition.Elements.Add(new FlowEvent {
            Name = "timer", Position = EventPosition.IntermediateCatch,
            Definition = new TimerDefinition { Name = "deadline", TimerType = TimerType.Duration, TimeExpression = "PT1H" },
        });

        var error = await Assert.ThrowsAsync<FailedPreconditionException>(
            () => handler.ArmAsync(Context(process, definition, "timer")).AsTask());
        Assert.Equal(FlowResources.FLOW_TIMER_REQUIRES_SCHEDULING, Assert.Single(error.Details!.OfType<ErrorInfoDetail>()).Reason);
    }

    [Fact]
    public async SystemTask UnschedulesBoundaryTimer_WhenActiveHostIsTerminated() {
        var unscheduled = new List<string>();
        var unitOfWork  = Mock.Of<IUnitOfWork>();
        var participant = CreateParticipant(
            onUnschedule: (name, tx) => {
                Assert.Same(unitOfWork, tx);
                unscheduled.Add(name);
            });

        var jobs = new Mock<IRepository<SchemataJob>>();
        jobs.Setup(r => r.FirstOrDefaultAsync(
                It.IsAny<Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .ReturnsAsync((Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>> query, CancellationToken _, QueryOptions options) => {
                Assert.True(options.IgnoreCache);
                return query(new[] { new SchemataJob {
                    Key           = "flow-A8E544AD2CD39EB9F9D430F9AD3A225F4917F11E271BCAB16B698D79C3E6C390",
                    CanonicalName = "jobs/boundary",
                } }.AsQueryable()).FirstOrDefault();
            });

        var services = CreateBaseServices(participant).AddSingleton(jobs.Object).BuildServiceProvider();
        var handler  = new FlowTimerCatchHandler<SchemataJob, SchemataJobExecution>(services);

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
                                       status: "Cancelled", unitOfWork: unitOfWork));

        Assert.Equal(["jobs/boundary"], unscheduled);
        jobs.Verify(r => r.Join(unitOfWork), Times.Once);
    }

    [Fact]
    public async SystemTask KeepsBoundaryTimer_WhenHostRemainsActive() {
        var scheduled   = new List<SchemataJob>();
        var unscheduled = new List<string>();
        var participant = CreateParticipant(
            onSchedule: (job, _, _, _) => scheduled.Add(job),
            onUnschedule: (name, _) => unscheduled.Add(name));

        var services = CreateBaseServices(participant).BuildServiceProvider();
        var handler  = new FlowTimerCatchHandler<SchemataJob, SchemataJobExecution>(services);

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

        Assert.Empty(scheduled);
        Assert.Empty(unscheduled);
    }

    [Fact]
    public async SystemTask KeepsWaitingTimer_WhenWaitDidNotReenter_AndRearms_WhenWaitReenters() {
        var scheduled   = new List<SchemataJob>();
        var unscheduled = new List<string>();
        var participant = CreateParticipant(
            onSchedule: (job, _, _, _) => scheduled.Add(job),
            onUnschedule: (name, _) => unscheduled.Add(name));

        var services = CreateBaseServices(participant).BuildServiceProvider();
        var handler  = new FlowTimerCatchHandler<SchemataJob, SchemataJobExecution>(services);

        var timer = new FlowEvent {
            Name       = "wait-timer",
            Position   = EventPosition.IntermediateCatch,
            Definition = new TimerDefinition { Name = "t", TimerType = TimerType.Duration, TimeExpression = "PT1H" },
        };
        var definition = new ProcessDefinition();
        definition.Elements.Add(timer);
        var process = new SchemataProcess { CanonicalName = "processes/p1" };

        // Same wait without a Move transition having a Posterior preserves the existing registration.
        await handler.ArmAsync(Context(process, definition, "wait-timer", previousWaitingAtName: "wait-timer"));
        Assert.Empty(scheduled);
        Assert.Empty(unscheduled);

        // Leaving and re-entering the same wait produces a Move transition with Posterior and rearms.
        var reenter = Context(process, definition, "wait-timer", previousWaitingAtName: "wait-timer");
        var reenterContext = new FlowTransitionContext {
            UnitOfWork            = reenter.UnitOfWork,
            Definition            = definition,
            Token                 = reenter.Token,
            PreviousWaitingAtName = "wait-timer",
            Snapshot = new() {
                Process = process,
                Tokens  = [],
                Transitions = [
                    new SchemataProcessTransition {
                        Token     = reenter.Token.CanonicalName,
                        Kind      = TransitionKind.Move,
                        Previous  = "wait-timer",
                        Posterior = "wait-timer",
                        Event     = "redo",
                    },
                ],
            },
        };
        await handler.ArmAsync(reenterContext);
        Assert.Single(scheduled);
        Assert.Empty(unscheduled);
    }

    private static IServiceCollection CreateBaseServices(IScheduleTransaction<SchemataJob, SchemataJobExecution, IUnitOfWork> participant) {
        var registry = new Mock<IScheduledJobRegistry>();
        registry.Setup(r => r.ResolveKey(typeof(FlowTimerJob<SchemataJob>))).Returns(FlowTimerJob<SchemataJob>.JobKey);
        return new ServiceCollection()
            .AddSchemataJsonSerializer()
            .AddSingleton<TimeProvider>(new FakeTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero)))
            .AddSingleton(Mock.Of<IScheduler<SchemataJob, SchemataJobExecution>>())
            .AddSingleton(participant)
            .AddSingleton(registry.Object);
    }

    private static IScheduleTransaction<SchemataJob, SchemataJobExecution, IUnitOfWork> CreateParticipant(
        Action<SchemataJob, IReadOnlyDictionary<string, string?>?, bool, IUnitOfWork>? onSchedule   = null,
        Action<string, IUnitOfWork>?                                                   onUnschedule = null
    ) {
        var participant = new Mock<IScheduleTransaction<SchemataJob, SchemataJobExecution, IUnitOfWork>>(MockBehavior.Strict);
        if (onSchedule is not null) {
            participant.Setup(p => p.ScheduleAsync(
                           It.IsAny<SchemataJob>(),
                           It.IsAny<IReadOnlyDictionary<string, string?>?>(),
                           It.IsAny<bool>(),
                           It.IsAny<IUnitOfWork>(),
                           It.IsAny<CancellationToken>()))
                       .Callback<SchemataJob, IReadOnlyDictionary<string, string?>?, bool, IUnitOfWork, CancellationToken>(
                           (job, vars, replace, tx, _) => onSchedule(job, vars, replace, tx))
                       .Returns(SystemTask.CompletedTask);
        }

        if (onUnschedule is not null) {
            participant.Setup(p => p.UnscheduleAsync(
                           It.IsAny<string>(),
                           It.IsAny<IUnitOfWork>(),
                           It.IsAny<CancellationToken>()))
                       .Callback<string, IUnitOfWork, CancellationToken>((name, tx, _) => onUnschedule(name, tx))
                       .Returns(SystemTask.CompletedTask);
        }

        return participant.Object;
    }

    private static FlowTransitionContext Context(
        SchemataProcess   process,
        ProcessDefinition definition,
        string?           waitingAtName,
        string?           stateName             = null,
        string?           previousWaitingAtName = null,
        string?           previousStateName     = null,
        string?           status                = null,
        IUnitOfWork?      unitOfWork            = null
    ) {
        var token = new TokenSnapshot {
            CanonicalName = $"{process.CanonicalName}/tokens/t1",
            ScopeName     = string.Empty,
            StateName     = stateName ?? waitingAtName ?? "post-wait",
            WaitingAtName = waitingAtName,
            Status        = status ?? (waitingAtName is null ? "Active" : "Waiting"),
        };

        return new() {
            UnitOfWork = unitOfWork ?? Mock.Of<IUnitOfWork>(),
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
