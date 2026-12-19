using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Scheduling.Handlers;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton;
using Schemata.Scheduling.Skeleton.Commands;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Flow.Scheduling.Runtime;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Messaging.Skeleton;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;
using SystemTask = System.Threading.Tasks.Task;

using Schemata.Abstractions.Advisors;
namespace Schemata.Flow.Tests;

public class FlowTimerJobShould
{
    [Fact]
    [Trait("Layer", "Unit")]
    public async SystemTask Timer_Job_Carries_Process_Canonical_Subject() {
        ScheduleJobRequest<SchemataJob>? scheduled = null;
        var dispatcher = new Mock<IRequestDispatcher>();
        dispatcher.Setup(value => value.SendAsync<ScheduleJobRequest<SchemataJob>, Unit>(
                It.IsAny<ScheduleJobRequest<SchemataJob>>(), It.IsAny<CancellationToken>()))
            .Callback<ScheduleJobRequest<SchemataJob>, CancellationToken>((request, _) => scheduled = request)
            .ReturnsAsync(Unit.Value);
        using var services = new ServiceCollection().AddSchemataJsonSerializer().AddSingleton(dispatcher.Object)
            .AddSingleton(Mock.Of<IScheduler<SchemataJob, SchemataJobExecution>>())
            .AddSingleton<IScheduledJobRegistry, DefaultScheduledJobRegistry>().BuildServiceProvider();
        var definition = new ProcessDefinition();
        definition.Elements.Add(new FlowEvent {
            Name = "timer", Position = EventPosition.IntermediateCatch,
            Definition = new TimerDefinition { TimerType = TimerType.Duration, TimeExpression = "PT1H", Name = "t" },
        });
        var context = new FlowTransitionContext {
            UnitOfWork = Mock.Of<IUnitOfWork>(),
            Definition = definition,
            Snapshot = new() { Process = new() { CanonicalName = "processes/owner" }, Tokens = [], Transitions = [] },
            Token = new() { CanonicalName = "processes/owner/tokens/one", ScopeName = string.Empty,
                StateName = "timer", WaitingAtName = "timer", Status = "Waiting" },
        };
        await new FlowTimerCatchHandler<SchemataJob, SchemataJobExecution>(services).ArmAsync(context);
        Assert.NotNull(scheduled);
        Assert.Equal("processes/owner", scheduled.Job.Subject);
    }

    [Fact]
    public async SystemTask MissingProcessName_Throws() {
        var job = new FlowTimerJob<SchemataJob>(new ServiceCollection().BuildServiceProvider());

        await Assert.ThrowsAsync<FailedPreconditionException>(() => job.ExecuteAsync(
            new() { Variables = new Dictionary<string, string?>() }, CancellationToken.None));
    }

    [Fact]
    public async SystemTask MissingTokenName_Throws() {
        var job = new FlowTimerJob<SchemataJob>(new ServiceCollection().BuildServiceProvider());

        var context = new JobContext {
            Variables = new Dictionary<string, string?> { ["processName"] = "processes/p1" },
        };

        await Assert.ThrowsAsync<FailedPreconditionException>(() => job.ExecuteAsync(context, CancellationToken.None));
    }

    [Fact]
    public async SystemTask MissingTimerDefinition_Throws() {
        var job = new FlowTimerJob<SchemataJob>(new ServiceCollection().BuildServiceProvider());

        var context = new JobContext {
            Variables = new Dictionary<string, string?> {
                ["processName"] = "processes/p1",
                ["tokenName"]   = "processes/p1/tokens/t1",
            },
        };

        await Assert.ThrowsAsync<FailedPreconditionException>(() => job.ExecuteAsync(context, CancellationToken.None));
    }

    [Fact]
    public async SystemTask MissingElementName_Throws() {
        var job     = new FlowTimerJob<SchemataJob>(new ServiceCollection().BuildServiceProvider());
        var context = Firing(Guid.NewGuid());
        context.Variables = new Dictionary<string, string?>(context.Variables.Where(pair => pair.Key != "elementName"));

        await Assert.ThrowsAsync<FailedPreconditionException>(() => job.ExecuteAsync(context, CancellationToken.None));
    }

    [Fact]
    public async SystemTask StaleFiring_WithoutPersistedJob_Throws() {
        var job = new FlowTimerJob<SchemataJob>(new ServiceCollection().BuildServiceProvider());

        var exception = await Assert.ThrowsAsync<FailedPreconditionException>(
            () => job.ExecuteAsync(Firing(Guid.NewGuid(), job: null), CancellationToken.None));

        AssertStale(exception);
    }

    [Fact]
    public async SystemTask StaleFiring_WhenRegistrationIsGone_Throws() {
        var job = new FlowTimerJob<SchemataJob>(ProviderReturning(null));

        var exception = await Assert.ThrowsAsync<FailedPreconditionException>(
            () => job.ExecuteAsync(Firing(Guid.NewGuid()), CancellationToken.None));

        AssertStale(exception);
    }

    [Fact]
    public async SystemTask StaleFiring_WhenRegistrationWasCancelled_Throws() {
        var version = Guid.NewGuid();
        var job     = new FlowTimerJob<SchemataJob>(ProviderReturning(Registration(JobState.Paused, version)));

        var exception = await Assert.ThrowsAsync<FailedPreconditionException>(
            () => job.ExecuteAsync(Firing(version), CancellationToken.None));

        AssertStale(exception);
    }

    [Fact]
    public async SystemTask StaleFiring_WhenRegistrationWasReplaced_Throws() {
        var job = new FlowTimerJob<SchemataJob>(ProviderReturning(Registration(JobState.Active, Guid.NewGuid())));

        var exception = await Assert.ThrowsAsync<FailedPreconditionException>(
            () => job.ExecuteAsync(Firing(Guid.NewGuid()), CancellationToken.None));

        AssertStale(exception);
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("processName", "processes/other")]
    [InlineData("tokenName", "processes/p1/tokens/other")]
    [InlineData("elementName", "other-catch")]
    [InlineData("timerDef", """{"Name":"t","TimerType":"Duration","TimeExpression":"PT2H"}""")]
    public async SystemTask Current_Generation_Rejects_Changes_To_The_Persisted_Binding(string key, string overrideValue) {
        var version = Guid.NewGuid();
        var runEvent = new Mock<IRequestHandler<RunEventRequest, ProcessSnapshot>>(MockBehavior.Strict);
        using var provider = ProviderReturning(Registration(JobState.Active, version), runEvent);
        var job = new FlowTimerJob<SchemataJob>(provider);
        var context = Firing(version);
        context.Variables = new Dictionary<string, string?>(context.Variables) { [key] = overrideValue };

        var exception = await Assert.ThrowsAsync<FailedPreconditionException>(() => job.ExecuteAsync(context, CancellationToken.None));

        AssertStale(exception);
        runEvent.VerifyNoOtherCalls();
    }

    [Fact]
    public async SystemTask Current_Firing_Dispatches_The_RunEvent_Without_A_Caller() {
        var fired   = new List<RunEventRequest>();
        var runEvent = new Mock<IRequestHandler<RunEventRequest, ProcessSnapshot>>();
        runEvent.Setup(h => h.HandleAsync(It.IsAny<RunEventRequest>(),It.IsAny<AdviceContext>(),  It.IsAny<CancellationToken>()))
                .Callback<RunEventRequest, AdviceContext, CancellationToken>((request, _, _) => fired.Add(request))
                .ReturnsAsync(new ProcessSnapshot {
                    Process     = new SchemataProcess(),
                    Tokens      = [],
                    Transitions = [],
                });
        var version = Guid.NewGuid();
        var job     = new FlowTimerJob<SchemataJob>(ProviderReturning(Registration(JobState.Active, version), runEvent));

        await job.ExecuteAsync(Firing(version), CancellationToken.None);

        var request = Assert.Single(fired);
        Assert.Equal("processes/p1", request.ProcessCanonicalName);
        Assert.Equal("processes/p1/tokens/t1", request.Token);
        Assert.Equal("t", Assert.IsType<TimerDefinition>(request.Trigger).Name);
        Assert.Null(request.Principal);
    }

    private const string JobName = "jobs/flow-p1-timer-catch-t1";

    private static JobContext Firing(Guid scheduleVersion, string? job = JobName) {
        var timerDef = JsonSerializer.Serialize(
            new TimerDefinition { Name = "t", TimerType = TimerType.Duration, TimeExpression = "PT1H" },
            SchemataJson.Default);
        return new() {
            Job = job,
            Variables = new Dictionary<string, string?> {
                ["processName"] = "processes/p1",
                ["tokenName"]   = "processes/p1/tokens/t1",
                ["elementName"] = "timer-catch",
                ["timerDef"]    = timerDef,
            },
            Execution = new() { ScheduleVersion = scheduleVersion },
        };
    }

    private static SchemataJob Registration(JobState state, Guid version) {
        return new() {
            CanonicalName = JobName,
            Key = "flow-D7640C1BE224E8DCAC1CB0F73929A61E47BE2E426D012E2D1F165B3F9AC2D7A8",
            Subject = "processes/p1",
            JobKey = FlowTimerJob<SchemataJob>.JobKey,
            State = state,
            ScheduleVersion = version,
            Variables = new(Firing(version).Variables),
        };
    }

    private static ServiceProvider ProviderReturning(
        SchemataJob? row,
        Mock<IRequestHandler<RunEventRequest, ProcessSnapshot>>? runEvent = null) {
        var jobs = new Mock<IRepository<SchemataJob>>();
        jobs.Setup(r => r.FirstOrDefaultAsync(
                It.IsAny<Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .ReturnsAsync((Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>> query, CancellationToken _, QueryOptions _) =>
                 query((row is null ? Enumerable.Empty<SchemataJob>() : new[] { row }).AsQueryable()).FirstOrDefault());
        var services = new ServiceCollection()
            .AddSchemataJsonSerializer()
            .AddSingleton(jobs.Object)
            .AddSingleton<IScheduledJobRegistry, DefaultScheduledJobRegistry>();
        if (runEvent is not null) {
            services.AddInProcessRequestDispatcher();
            services.AddSingleton(runEvent.Object);
        }

        return services.BuildServiceProvider();
    }

    private static void AssertStale(FailedPreconditionException exception) {
        var info = Assert.Single(exception.Details!.OfType<ErrorInfoDetail>());
        Assert.Equal(FlowResources.FLOW_TIMER_STALE_FIRING, info.Reason);
    }

}
