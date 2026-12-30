using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Scheduling.Runtime;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Dispatch;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;
using SystemTask = System.Threading.Tasks.Task;

using Schemata.Abstractions.Advisors;
namespace Schemata.Flow.Scheduling.Tests;

public sealed class FlowTimerJobValidationShould
{

    [Theory]
    [InlineData("processName")]
    [InlineData("tokenName")]
    [InlineData("elementName")]
    [InlineData("timerDef")]
    public async SystemTask Names_The_Only_Missing_Timer_Variable(string variable) {
        var version = Guid.NewGuid();
        using var services = ProviderReturning(Registration(JobState.Active, version));
        var job = new FlowTimerJob<SchemataJob>();
        var context = Firing(version);
        var variables = new Dictionary<string, string?>(context.Variables);
        variables.Remove(variable);
        context.Variables = variables;

        var error = await Assert.ThrowsAsync<FailedPreconditionException>(
            () => job.ExecuteAsync(context, new AdviceContext(services), CancellationToken.None));

        var info = Assert.Single(error.Details!.OfType<ErrorInfoDetail>());
        Assert.Equal(FlowResources.FLOW_TIMER_MISSING_VARIABLE, info.Reason);
        Assert.Equal(variable, info.Metadata?["variable"]);
    }

    [Fact]
    public async SystemTask StaleFiring_WithoutPersistedJob_Throws() {
        using var services = new ServiceCollection().BuildServiceProvider();
        var job = new FlowTimerJob<SchemataJob>();

        var exception = await Assert.ThrowsAsync<FailedPreconditionException>(
            () => job.ExecuteAsync(Firing(Guid.NewGuid(), job: null), new AdviceContext(services), CancellationToken.None));

        AssertStale(exception);
    }

    [Fact]
    public async SystemTask StaleFiring_WhenRegistrationIsGone_Throws() {
        using var provider = ProviderReturning(null);
        var job = new FlowTimerJob<SchemataJob>();

        var exception = await Assert.ThrowsAsync<FailedPreconditionException>(
            () => job.ExecuteAsync(Firing(Guid.NewGuid()), new AdviceContext(provider), CancellationToken.None));

        AssertStale(exception);
    }

    [Fact]
    public async SystemTask StaleFiring_WhenRegistrationWasCancelled_Throws() {
        var version = Guid.NewGuid();
        using var provider = ProviderReturning(Registration(JobState.Paused, version));
        var job = new FlowTimerJob<SchemataJob>();

        var exception = await Assert.ThrowsAsync<FailedPreconditionException>(
            () => job.ExecuteAsync(Firing(version), new AdviceContext(provider), CancellationToken.None));

        AssertStale(exception);
    }

    [Fact]
    public async SystemTask StaleFiring_WhenRegistrationWasReplaced_Throws() {
        using var provider = ProviderReturning(Registration(JobState.Active, Guid.NewGuid()));
        var job = new FlowTimerJob<SchemataJob>();

        var exception = await Assert.ThrowsAsync<FailedPreconditionException>(
            () => job.ExecuteAsync(Firing(Guid.NewGuid()), new AdviceContext(provider), CancellationToken.None));

        AssertStale(exception);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async SystemTask ManualRun_WithoutOccurrenceTime_Throws_Stale() {
        var version  = Guid.NewGuid();
        var runTimer = new Mock<IRequestExecutor>(MockBehavior.Strict);
        using var provider = ProviderReturning(Registration(JobState.Active, version), runTimer);
        var job     = new FlowTimerJob<SchemataJob>();
        var context = Firing(version);
        context.Execution!.OccurrenceTime = null;

        var exception = await Assert.ThrowsAsync<FailedPreconditionException>(
            () => job.ExecuteAsync(context, new AdviceContext(provider), CancellationToken.None));

        AssertStale(exception);
        runTimer.VerifyNoOtherCalls();
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async SystemTask MissingExecutionUid_Throws_Stale() {
        var version  = Guid.NewGuid();
        var runTimer = new Mock<IRequestExecutor>(MockBehavior.Strict);
        using var provider = ProviderReturning(Registration(JobState.Active, version), runTimer);
        var job     = new FlowTimerJob<SchemataJob>();
        var context = Firing(version, executionUid: Guid.Empty);

        var exception = await Assert.ThrowsAsync<FailedPreconditionException>(
            () => job.ExecuteAsync(context, new AdviceContext(provider), CancellationToken.None));

        AssertStale(exception);
        runTimer.VerifyNoOtherCalls();
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("processName", "processes/other")]
    [InlineData("tokenName", "processes/p1/tokens/other")]
    [InlineData("elementName", "other-catch")]
    [InlineData("timerDef", """{"Name":"t","TimerType":"Duration","TimeExpression":"PT2H"}""")]
    public async SystemTask Current_Generation_Rejects_Changes_To_The_Persisted_Binding(string key, string overrideValue) {
        var version  = Guid.NewGuid();
        var runTimer = new Mock<IRequestExecutor>(MockBehavior.Strict);
        using var provider = ProviderReturning(Registration(JobState.Active, version), runTimer);
        var job = new FlowTimerJob<SchemataJob>();
        var context = Firing(version);
        context.Variables = new Dictionary<string, string?>(context.Variables) { [key] = overrideValue };

        var exception = await Assert.ThrowsAsync<FailedPreconditionException>(() => job.ExecuteAsync(context, new AdviceContext(provider), CancellationToken.None));

        AssertStale(exception);
        runTimer.VerifyNoOtherCalls();
    }

    [Fact]
    public async SystemTask Current_Firing_Dispatches_The_RunTimer_Request_With_Occurrence_Identity() {
        var fired = new TaskCompletionSource<RunTimerRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<ProcessSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runTimer = new Mock<IRequestExecutor>(MockBehavior.Strict);
        runTimer.Setup(h => h.ExecuteAsync<RunTimerRequest, ProcessSnapshot>(
                    It.IsAny<RunTimerRequest>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                .Returns((RunTimerRequest request, AdviceContext _, CancellationToken _) => {
                    fired.SetResult(request);
                    return finish.Task;
                });
        var version      = Guid.NewGuid();
        var executionUid = Guid.NewGuid();
        using var provider = ProviderReturning(Registration(JobState.Active, version), runTimer);
        var job = new FlowTimerJob<SchemataJob>();

        var execution = job.ExecuteAsync(Firing(version, executionUid: executionUid), new AdviceContext(provider), CancellationToken.None);
        var timeout = TimeSpan.FromSeconds(5);
        RunTimerRequest request;
        try {
            request = await fired.Task.WaitAsync(timeout);
            Assert.False(execution.IsCompleted);
        } finally {
            finish.TrySetResult(new() { Process = new(), Tokens = [], Transitions = [] });
            await execution.WaitAsync(timeout);
        }
        Assert.Equal("processes/p1", request.ProcessCanonicalName);
        Assert.Equal("processes/p1/tokens/t1", request.Token);
        Assert.Equal("timer-catch", request.Element);
        Assert.Equal("t", request.Trigger.Name);
        Assert.Equal(JobName, request.Job);
        Assert.Equal(version, request.ScheduleVersion);
        Assert.Equal(executionUid, request.ExecutionUid);
        runTimer.Verify(h => h.ExecuteAsync<RunTimerRequest, ProcessSnapshot>(
            request, It.IsAny<AdviceContext>(), CancellationToken.None), Times.Once);
        runTimer.VerifyNoOtherCalls();
    }

    private const string JobName = "jobs/flow-p1-timer-catch-t1";

    private static JobContext Firing(Guid scheduleVersion, string? job = JobName, Guid? executionUid = null) {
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
            Execution = new() {
                Uid             = executionUid ?? Guid.NewGuid(),
                OccurrenceTime  = DateTime.UtcNow,
                ScheduleVersion = scheduleVersion,
            },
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
        Mock<IRequestExecutor>? runTimer = null) {
        var jobs = new Mock<IRepository<SchemataJob>>();
        jobs.Setup(r => r.FirstOrDefaultAsync(
                It.IsAny<Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .ReturnsAsync((Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>> query, CancellationToken _, QueryOptions _) =>
                 query((row is null ? Enumerable.Empty<SchemataJob>() : new[] { row }).AsQueryable()).FirstOrDefault());
        var registry = new Mock<IScheduledJobRegistry>();
        registry.Setup(r => r.ResolveKey(typeof(FlowTimerJob<SchemataJob>))).Returns(FlowTimerJob<SchemataJob>.JobKey);
        var services = new ServiceCollection()
            .AddSchemataJsonSerializer()
            .AddSingleton(jobs.Object)
            .AddSingleton(registry.Object);
        if (runTimer is not null) {
            services.AddSingleton(runTimer.Object);
        }

        return services.BuildServiceProvider();
    }

    private static void AssertStale(FailedPreconditionException exception) {
        var info = Assert.Single(exception.Details!.OfType<ErrorInfoDetail>());
        Assert.Equal(FlowResources.FLOW_TIMER_STALE_FIRING, info.Reason);
    }

}
