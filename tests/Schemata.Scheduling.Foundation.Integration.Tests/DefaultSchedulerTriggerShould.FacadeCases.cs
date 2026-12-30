using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Event.Skeleton;
using Schemata.Scheduling.Foundation.Commands;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Commands;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

public sealed partial class DefaultSchedulerTriggerShould
{
    [Fact]
    public async Task Trigger_BeforeTheSchedulerStarts_IsRejected() {
        await using var harness = CreateHarness();

        // The scheduler begins stopped; a fire accepted here would never be drained.
        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await harness.Scheduler.TriggerAsync<SampleJob>(new(), CancellationToken.None));
    }

    [Fact]
    public async Task Trigger_ReturnsAPendingExecution_AndPersistsIt() {
        await using var harness = await StartedHarness();

        var execution = await harness.Scheduler.TriggerAsync<SampleJob>(
            new() { Job = "jobs/sample" }, CancellationToken.None);

        Assert.Equal(ExecutionState.Pending, execution.State);
        Assert.Same(execution, Assert.Single(harness.Persisted));
    }

    [Fact]
    public async Task Future_Trigger_With_A_Bus_But_Without_The_Bridge_Remains_Pending_And_Silent() {
        var events = new Mock<IEventBus>(MockBehavior.Strict);
        await using var harness = CreateHarness(configure: services => services.AddSingleton(events.Object));
        await harness.Scheduler.StartAsync(CancellationToken.None);
        var delay = TimeSpan.FromHours(1);
        var due = harness.Clock.GetUtcNow().UtcDateTime.Add(delay);

        var execution = await harness.Scheduler.TriggerAsync<SampleJob>(
            new() { Job = "jobs/sample", StartTime = due }, CancellationToken.None);

        Assert.Equal(ExecutionState.Pending, execution.State);
        Assert.Equal(due, execution.StartTime);
        var pending = Assert.Single(harness.Persisted);
        Assert.Equal(execution.Uid, pending.Uid);
        Assert.Equal(ExecutionState.Pending, pending.State);
        Assert.Equal(due, pending.StartTime);
        harness.Clock.Advance(delay - TimeSpan.FromTicks(1));
        Assert.Equal(1, harness.Scheduler.EntryCount);
        events.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Trigger_AddressesTheExecutionAsAnOperation() {
        await using var harness = await StartedHarness();

        var execution = await harness.Scheduler.TriggerAsync<SampleJob>(
            new() { Job = "jobs/sample" }, CancellationToken.None);

        Assert.Equal($"operations/{execution.Name}", execution.CanonicalName);
        Assert.Equal("jobs/sample", execution.Job);
    }

    [Fact]
    public async Task Trigger_FillsTheContextTheCallerLeftBlank() {
        await using var harness = await StartedHarness();
        var context = new JobContext { Job = "jobs/sample" };

        var execution = await harness.Scheduler.TriggerAsync<SampleJob>(context, CancellationToken.None);

        Assert.NotNull(context.ExecutionUid);
        Assert.NotNull(context.StartTime);
        Assert.Equal("sample-key", context.JobKey);
        Assert.Same(execution, context.Execution);
    }

    [Fact]
    public async Task Trigger_KeepsTheExecutionIdentityTheCallerSupplied() {
        await using var harness = await StartedHarness();
        var uid     = Guid.NewGuid();

        var execution = await harness.Scheduler.TriggerAsync<SampleJob>(
            new() { Job = "jobs/sample", ExecutionUid = uid }, CancellationToken.None);

        Assert.Equal(uid, execution.Uid);
        Assert.Equal("consumer-execution", execution.Name);
    }

    [Fact]
    public async Task Trigger_StampsTheJobKeyResolvedFromTheJobType() {
        await using var harness = await StartedHarness();

        var execution = await harness.Scheduler.TriggerAsync<SampleJob>(
            new() { Job = "jobs/sample" }, CancellationToken.None);

        Assert.Equal("sample-key", execution.JobKey);
    }

    [Fact]
    public async Task Trigger_Resolves_Short_Name_To_Stored_Canonical_Reference() {
        await using var harness = CreateHarness(new() { Name = "sample", CanonicalName = "jobs/sample", ScheduleVersion = Guid.NewGuid() });
        await harness.Scheduler.StartAsync(CancellationToken.None);
        var context = new JobContext { Job = "sample" };
        var execution = await harness.Scheduler.TriggerAsync<SampleJob>(context, CancellationToken.None);
        Assert.Equal("jobs/sample", execution.Job);
        Assert.Equal("jobs/sample", context.Job);
    }

    [Fact]
    public async Task Trigger_With_Unapplied_Execution_Creation_Throws_And_Persists_Nothing() {
        await using var harness = CreateHarness(executionCreateResult: MutationResult.NoWrite);
        await harness.Scheduler.StartAsync(CancellationToken.None);

        await Assert.ThrowsAsync<FailedPreconditionException>(
            async () => await harness.Scheduler.TriggerAsync<SampleJob>(
                new() { Job = "jobs/sample", StartTime = harness.Clock.GetUtcNow().UtcDateTime.AddHours(1) }, CancellationToken.None));

        Assert.Empty(harness.Persisted);
        Assert.Equal(0, harness.Scheduler.EntryCount);
    }

    [Fact]
    public async Task Trigger_Of_Stored_Job_Restores_The_Stored_Message_Context() {
        await using var harness = CreateHarness(new() {
            Name            = "sample",
            CanonicalName   = "jobs/sample",
            ScheduleVersion = Guid.NewGuid(),
            MessageContext  = new Dictionary<string, string?> { ["tenant"] = "acme" },
        });
        await harness.Scheduler.StartAsync(CancellationToken.None);

        var context    = new JobContext { Job = "jobs/sample" };
        var execution  = await harness.Scheduler.TriggerAsync<SampleJob>(context, CancellationToken.None);

        Assert.NotNull(execution.MessageContext);
        Assert.Equal("acme", execution.MessageContext["tenant"]);
    }

    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData(null, null)]
    [InlineData("reports/stored", null)]
    [InlineData("reports/stored", "reports/explicit")]
    [InlineData(null, "reports/explicit")]
    public async Task Trigger_Preserves_Explicit_Subject_Or_Stored_Fallback(string? stored, string? supplied) {
        await using var harness = CreateHarness(new() {
            Name = "sample", CanonicalName = "jobs/sample", Subject = stored,
            ArgsJson = "reports/decoy", Variables = new() { ["subject"] = "reports/decoy" },
            MessageContext = new() { ["tenant"] = "tenants/decoy" },
        });
        await harness.Scheduler.StartAsync(CancellationToken.None);
        try {
            var execution = await harness.Scheduler.TriggerAsync<SampleJob>(new() {
                Job = "jobs/sample", Subject = supplied, ArgsJson = "reports/other",
                Variables = new Dictionary<string, string?> { ["subject"] = "reports/other" },
            }, CancellationToken.None);
            Assert.Equal(supplied ?? stored, Assert.Single(harness.Persisted).Subject);
            Assert.Equal(supplied ?? stored, OperationMapper.FromExecution(execution).Metadata?.Subject);
        } finally {
            await harness.Scheduler.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Nested_Trigger_Executes_Locally_Without_Public_Dispatcher_And_Populates_Context() {
        var outbound = new Mock<IRequestDispatcher>(MockBehavior.Strict);
        await using var harness = CreateHarness(configure: services => services.AddSingleton(outbound.Object));
        await harness.Scheduler.StartAsync(CancellationToken.None);
        var uid = Guid.NewGuid();
        var due = harness.Clock.GetUtcNow().UtcDateTime.AddMinutes(5);
        var context = new JobContext {
            Job          = "jobs/sample",
            Subject      = "orders/1",
            ExecutionUid = uid,
            StartTime    = due,
            Method       = "export",
            ArgsJson     = """{"id":1}""",
            Variables    = new Dictionary<string, string?> { ["key"] = "lower", ["Key"] = "upper" },
        };

        await using var scope = harness.Services.CreateAsyncScope();
        var execution = await harness.Scheduler.TriggerAsync<SampleJob>(
            context, new AdviceContext(scope.ServiceProvider), CancellationToken.None);

        Assert.Equal(uid, execution.Uid);
        Assert.Equal("operations/consumer-execution", execution.CanonicalName);
        Assert.Equal("sample-key", execution.JobKey);
        Assert.Equal(due, execution.StartTime);
        Assert.Equal("export", execution.Method);
        Assert.Equal("""{"id":1}""", execution.ArgsJson);
        Assert.Equal("orders/1", execution.Subject);
        Assert.Equal("lower", execution.Variables!["key"]);
        Assert.Equal("upper", execution.Variables["Key"]);
        Assert.Equal("sample-key", context.JobKey);
        Assert.Equal(uid, context.ExecutionUid);
        Assert.Equal(due, context.StartTime);
        Assert.Same(execution, context.Execution);
        Assert.Equal(1, harness.Scheduler.EntryCount);
        outbound.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Trigger_Rejects_Unregistered_Job_And_Mismatched_JobKey_Without_Mutating_Context() {
        await using var harness = await StartedHarness();
        var original = new JobContext { Job = "jobs/sample", JobKey = "wrong-key" };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Scheduler.TriggerAsync<SampleJob>(original, CancellationToken.None));
        Assert.Equal("wrong-key", original.JobKey);
        Assert.Null(original.ExecutionUid);
        Assert.Null(original.StartTime);
        Assert.Null(original.Execution);

        var unregistered = new JobContext { Job = "jobs/other" };
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Scheduler.TriggerAsync<UnregisteredJob>(unregistered, CancellationToken.None));
        Assert.Null(unregistered.JobKey);
        Assert.Null(unregistered.ExecutionUid);
        Assert.Null(unregistered.Execution);
    }

    [Fact]
    public async Task Trigger_Rejects_Unknown_Key_And_Persisted_JobKey_Mismatch_Without_Mutating_Context() {
        await using var harness = CreateHarness(new() {
            Name          = "sample",
            CanonicalName = "jobs/sample",
            JobKey        = "other-key",
        });
        await harness.Scheduler.StartAsync(CancellationToken.None);
        var context = new JobContext { Job = "jobs/sample" };

        await Assert.ThrowsAsync<FailedPreconditionException>(
            () => harness.Scheduler.TriggerAsync<SampleJob>(context, CancellationToken.None));
        Assert.Null(context.JobKey);
        Assert.Null(context.ExecutionUid);
        Assert.Null(context.StartTime);
        Assert.Null(context.Execution);
        Assert.Empty(harness.Persisted);

        var dispatcher = harness.Services.GetRequiredService<IRequestDispatcher>();
        await Assert.ThrowsAsync<FailedPreconditionException>(() =>
            dispatcher.SendAsync<TriggerJobRequest<SchemataJobExecution>, SchemataJobExecution>(
                new("unknown-key", new("jobs/absent", null, [], null, null, null, null)), CancellationToken.None));
        Assert.Empty(harness.Persisted);
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("rejected")]
    [InlineData("null-reply")]
    public async Task Trigger_Leaves_JobContext_Unchanged_On_Cancellation_Veto_Or_Null_Reply(string mode) {
        var context = new JobContext {
            Job       = "sample",
            Method    = "run",
            ArgsJson  = "{}",
            Variables = new Dictionary<string, string?> { ["k"] = "v" },
        };

        if (mode == "rejected") {
            await using var harness = CreateHarness(executionCreateResult: MutationResult.NoWrite);
            await harness.Scheduler.StartAsync(CancellationToken.None);
            await Assert.ThrowsAsync<FailedPreconditionException>(
                () => harness.Scheduler.TriggerAsync<SampleJob>(context, CancellationToken.None));
        } else {
            using var cts = new CancellationTokenSource();
            var dispatcher = new Mock<IRequestDispatcher>(MockBehavior.Strict);
            if (mode == "cancelled") {
                cts.Cancel();
                dispatcher.Setup(d => d.SendAsync<TriggerJobRequest<SchemataJobExecution>, SchemataJobExecution>(
                    It.IsAny<TriggerJobRequest<SchemataJobExecution>>(), It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new OperationCanceledException(cts.Token));
            } else {
                dispatcher.Setup(d => d.SendAsync<TriggerJobRequest<SchemataJobExecution>, SchemataJobExecution>(
                    It.IsAny<TriggerJobRequest<SchemataJobExecution>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((SchemataJobExecution)null!);
            }

            await using var harness = CreateHarness(configure: services => services.AddSingleton(dispatcher.Object));
            await harness.Scheduler.StartAsync(CancellationToken.None);

            if (mode == "cancelled") {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => harness.Scheduler.TriggerAsync<SampleJob>(context, cts.Token));
            } else {
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => harness.Scheduler.TriggerAsync<SampleJob>(context, CancellationToken.None));
            }
        }

        Assert.Equal("sample", context.Job);
        Assert.Null(context.JobKey);
        Assert.Null(context.ExecutionUid);
        Assert.Null(context.StartTime);
        Assert.Null(context.Execution);
    }

    [Fact]
    public async Task Schedule_Distinguishes_Leaving_Variables_Unchanged_From_Clearing_With_Null_And_Leaves_Input_Untouched_On_Failure() {
        var captured = new List<ScheduleJobRequest<SchemataJob>>();
        var dispatcher = new Mock<IRequestDispatcher>(MockBehavior.Strict);
        dispatcher.Setup(d => d.SendAsync<ScheduleJobRequest<SchemataJob>, SchemataJob>(
            It.IsAny<ScheduleJobRequest<SchemataJob>>(), It.IsAny<CancellationToken>()))
            .Callback<ScheduleJobRequest<SchemataJob>, CancellationToken>((request, _) => captured.Add(request))
            .ReturnsAsync((ScheduleJobRequest<SchemataJob> request, CancellationToken _) => {
                if (request.Job.Key == "null-reply") return null!;
                if (request.Job.Key == "fail") throw new FailedPreconditionException("vetoed");
                return new SchemataJob {
                    Uid             = Guid.NewGuid(),
                    Name            = "server-name",
                    CanonicalName   = "jobs/server-name",
                    Timestamp       = Guid.NewGuid(),
                    ScheduleVersion = Guid.NewGuid(),
                    NextRunTime     = request.Job.NextRunTime,
                };
            });

        await using var harness = CreateHarness(configure: services => services.AddSingleton(dispatcher.Object));
        await harness.Scheduler.StartAsync(CancellationToken.None);

        var keep = new SchemataJob {
            Key         = "keep",
            JobKey      = "sample-key",
            Variables   = new() { ["key"] = "lower", ["Key"] = "upper" },
            NextRunTime = harness.Clock.GetUtcNow().UtcDateTime.AddMinutes(10),
        };
        await harness.Scheduler.ScheduleAsync(keep, CancellationToken.None);
        Assert.Equal("jobs/server-name", keep.CanonicalName);
        Assert.False(captured[0].ReplaceVariables);
        Assert.Null(captured[0].Variables);
        var capturedVariables = captured[0].Job.Variables;
        Assert.NotNull(capturedVariables);
        Assert.Equal("lower", capturedVariables["key"]);
        Assert.Equal("upper", capturedVariables["Key"]);

        var clear = new SchemataJob {
            Key         = "clear",
            JobKey      = "sample-key",
            Variables   = new() { ["old"] = "value" },
            NextRunTime = harness.Clock.GetUtcNow().UtcDateTime.AddMinutes(10),
        };
        await harness.Scheduler.ScheduleAsync(clear, null, CancellationToken.None);
        Assert.True(captured[1].ReplaceVariables);
        Assert.Null(captured[1].Variables);

        foreach (var badKey in new[] { "fail", "null-reply" }) {
            var untouched = new SchemataJob {
                Key         = badKey,
                JobKey      = "sample-key",
                Variables   = new() { ["keep"] = "yes" },
                NextRunTime = harness.Clock.GetUtcNow().UtcDateTime.AddMinutes(5),
            };
            if (badKey == "fail") {
                await Assert.ThrowsAsync<FailedPreconditionException>(() => harness.Scheduler.ScheduleAsync(untouched, null, CancellationToken.None));
            } else {
                await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Scheduler.ScheduleAsync(untouched, null, CancellationToken.None));
            }
            Assert.Equal(Guid.Empty, untouched.Uid);
            Assert.Null(untouched.Name);
            Assert.Null(untouched.CanonicalName);
            Assert.Equal(Guid.Empty, untouched.ScheduleVersion);
            Assert.Equal("yes", untouched.Variables!["keep"]);
        }
    }

    private static async Task<Harness> StartedHarness() {
        var harness = CreateHarness();
        try {
            await harness.Scheduler.StartAsync(CancellationToken.None);
            return harness;
        } catch {
            await harness.DisposeAsync();
            throw;
        }
    }

    private static Harness CreateHarness(
        SchemataJob?                 persisted             = null,
        MutationResult               executionCreateResult = MutationResult.Applied,
        Action<IServiceCollection>?  configure             = null
    ) {
        var harness = new Harness();

        var registry = new Mock<IScheduledJobRegistry>();
        registry.Setup(r => r.ResolveKey(typeof(SampleJob))).Returns("sample-key");
        registry.Setup(r => r.Resolve("sample-key")).Returns(typeof(SampleJob));

        var jobs = new Mock<IRepository<SchemataJob>>();
        jobs.Setup(r => r.FirstOrDefaultAsync(It.IsAny<Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .Returns((Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>> query, CancellationToken _, QueryOptions _) =>
                ValueTask.FromResult(query(persisted is null ? Enumerable.Empty<SchemataJob>().AsQueryable() : new[] { persisted }.AsQueryable()).SingleOrDefault()));
        jobs.Setup(r => r.AddAsync(It.IsAny<SchemataJob>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>())).ReturnsAsync(MutationResult.Applied);
        jobs.Setup(r => r.UpdateAsync(It.IsAny<SchemataJob>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>())).ReturnsAsync(MutationResult.Applied);
        jobs.Setup(r => r.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        jobs.Setup(r => r.Begin()).Returns(CommittingUnit);

        var executions = new Mock<IRepository<SchemataJobExecution>>();
        executions.Setup(r => r.ListAsync(It.IsAny<Func<IQueryable<SchemataJobExecution>, IQueryable<SchemataJobExecution>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<SchemataJobExecution>, IQueryable<SchemataJobExecution>> _, CancellationToken _, QueryOptions _) => Empty());
        executions.Setup(r => r.AddAsync(It.IsAny<SchemataJobExecution>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()))
                  .ReturnsAsync((SchemataJobExecution execution, CancellationToken _, MutationOptions _) => {
                      if (executionCreateResult != MutationResult.Applied) {
                          return executionCreateResult;
                      }

                      if (execution.Uid == Guid.Empty) {
                          execution.Uid = Guid.NewGuid();
                      }

                      execution.Name = "consumer-execution";
                      execution.CanonicalName = "operations/consumer-execution";
                      harness.Persisted.Add(execution);
                      return MutationResult.Applied;
                  });
        executions.Setup(r => r.FirstOrDefaultAsync(It.IsAny<Func<IQueryable<SchemataJobExecution>, IQueryable<SchemataJobExecution>>>(),
                      It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .Returns((Func<IQueryable<SchemataJobExecution>, IQueryable<SchemataJobExecution>> query, CancellationToken _, QueryOptions _) =>
                new ValueTask<SchemataJobExecution?>(query(harness.Persisted.AsQueryable()).SingleOrDefault()));
        executions.Setup(r => r.UpdateAsync(It.IsAny<SchemataJobExecution>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>())).ReturnsAsync(MutationResult.Applied);
        executions.Setup(r => r.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        executions.Setup(r => r.Begin()).Returns(CommittingUnit);

        var collection = new ServiceCollection()
                      .AddScoped(typeof(IResourceMutation<>), typeof(ResourceMutation<>))
                      .AddSingleton(registry.Object)
                      .AddSingleton(jobs.Object)
                      .AddSingleton(executions.Object)
                      .AddSingleton<TimeProvider>(harness.Clock)
                      .AddSingleton<IOptions<SchemataSchedulingOptions>>(
                           Options.Create(new SchemataSchedulingOptions()))
                      .AddSchemataScheduling()
                      .AddSchemataSchedulingRepositoryStore();
        configure?.Invoke(collection);
        var services = collection.BuildServiceProvider();

        harness.Services  = services;
        harness.Scheduler = services.GetRequiredService<DefaultScheduler<SchemataJob, SchemataJobExecution>>();
        return harness;
    }

    private static async IAsyncEnumerable<SchemataJobExecution> Empty() {
        await Task.CompletedTask;
        yield break;
    }

    private static IUnitOfWork CommittingUnit() {
        var unit = new Mock<IUnitOfWork>(MockBehavior.Strict);
        unit.Setup(u => u.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        unit.Setup(u => u.DisposeAsync()).Returns(ValueTask.CompletedTask);
        return unit.Object;
    }

    private sealed class Harness : IAsyncDisposable
    {
        public DefaultScheduler<SchemataJob, SchemataJobExecution> Scheduler { get; set; } = null!;

        public ServiceProvider Services { get; set; } = null!;

        public ControllableTime Clock { get; } = new(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

        public List<SchemataJobExecution> Persisted { get; } = [];

        public async ValueTask DisposeAsync() {
            try {
                await Scheduler.StopAsync(CancellationToken.None);
            } finally {
                await Services.DisposeAsync();
            }
        }
    }

    private sealed class SampleJob : IScheduledJob
    {
        public Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) { return Task.CompletedTask; }
    }

    private sealed class UnregisteredJob : IScheduledJob
    {
        public Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) { return Task.CompletedTask; }
    }
}
