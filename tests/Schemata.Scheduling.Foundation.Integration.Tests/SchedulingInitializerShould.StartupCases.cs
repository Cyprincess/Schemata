using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Attributes;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

public partial class SchedulingInitializerShould
{
    [Fact]
    public async Task Startup_Retries_A_Transient_Store_Failure_In_A_Fresh_Scope() {
        var scopes = 0;
        var reads = 0;
        var delayed = new TaskCompletionSource<(TimerCallback Callback, object? State, TimeSpan Delay)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new Mock<TimeProvider>();
        clock.Setup(t => t.CreateTimer(It.IsAny<TimerCallback>(), It.IsAny<object?>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>()))
             .Returns<TimerCallback, object?, TimeSpan, TimeSpan>((callback, state, delay, _) => {
                 delayed.SetResult((callback, state, delay));
                 return Mock.Of<ITimer>();
             });
        await using var services = new ServiceCollection().AddScoped<IJobExecutionStore<SchemataJob, SchemataJobExecution>>(_ => {
            var id = Interlocked.Increment(ref scopes);
            var store = new Mock<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
            store.Setup(s => s.ListActiveJobsAsync(It.IsAny<CancellationToken>())).Returns(() => {
                Interlocked.Increment(ref reads);
                if (id == 2) throw new AbortedException();
                return ToAsyncJobs([]);
            });
            return store.Object;
        }).BuildServiceProvider();
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>();
        var initializer = new SchedulingInitializer<SchemataJob, SchemataJobExecution>(scheduler.Object,
            Options.Create(new SchemataSchedulingOptions { StartupRetryAttempts = 2, RetryJitterFactor = 0 }),
            services, new DefaultScheduledJobRegistry(), time: clock.Object);
        using var host = new CancellationTokenSource();
        var startup = initializer.StartAsync(host.Token);
        try {
            var timer = await delayed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(TimeSpan.FromMilliseconds(100), timer.Delay);
            Assert.Equal(1, Volatile.Read(ref reads));
            timer.Callback(timer.State);
            await startup.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, reads);
            Assert.Equal(4, scopes);
        } finally {
            if (!startup.IsCompleted) await host.CancelAsync();
            await initializer.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Startup_Does_Not_Replay_A_Scheduler_Callback_With_Unknown_Commit_Outcome() {
        var job = new SchemataJob { Name = "loaded", State = JobState.Active };
        var store = new Mock<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
        store.Setup(value => value.ListActiveJobsAsync(It.IsAny<CancellationToken>())).Returns(() => ToAsyncJobs([job]));
        await using var services = WithScopeBinding().AddSingleton(store.Object).BuildServiceProvider();

        var error = new AbortedException();
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>();
        scheduler.Setup(value => value.RescheduleAsync(job, It.IsAny<CancellationToken>())).ThrowsAsync(error);
        var initializer = new SchedulingInitializer<SchemataJob, SchemataJobExecution>(scheduler.Object,
            Options.Create(new SchemataSchedulingOptions { StartupRetryAttempts = 4 }), services, new DefaultScheduledJobRegistry());

        var failure = await Assert.ThrowsAsync<AbortedException>(() => initializer.StartAsync(default));

        Assert.Same(error, failure);
        scheduler.Verify(value => value.RescheduleAsync(job, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RefuseToStart_WhenNoExecutionStoreIsInstalled() {
        await using var services = new ServiceCollection()
            .AddSingleton(Mock.Of<IRepository<SchemataJob>>())
            .AddSingleton(Mock.Of<IRepository<SchemataJobExecution>>())
            .BuildServiceProvider();

        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>();
        var initializer = new SchedulingInitializer<SchemataJob, SchemataJobExecution>(scheduler.Object, Options.Create(new SchemataSchedulingOptions()),
                                                    services, new DefaultScheduledJobRegistry());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => initializer.StartAsync(CancellationToken.None));

        Assert.Contains(nameof(IJobExecutionStore<SchemataJob, SchemataJobExecution>), exception.Message);
        scheduler.Verify(s => s.StartAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task StartAsync_Awaits_Startup_Sources_Using_The_Selected_Scheduler_And_Surfaces_Errors() {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduled = new List<(SchemataJob Job, IReadOnlyDictionary<string, string?>? Vars, StartupContext Context)>();
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>(MockBehavior.Strict);
        scheduler.Setup(s => s.ScheduleAsync(
                It.IsAny<SchemataJob>(),
                It.IsAny<IReadOnlyDictionary<string, string?>?>(),
                It.IsAny<AdviceContext>(),
                It.IsAny<CancellationToken>(), null))
            .Returns(async (SchemataJob job, IReadOnlyDictionary<string, string?>? vars, AdviceContext parent,
                            CancellationToken token, ScheduleRevision? _) => {
                entered.SetResult();
                await release.Task.WaitAsync(token);
                scheduled.Add((job, vars, parent.ServiceProvider.GetRequiredService<StartupContext>()));
            });

        scheduler.Setup(s => s.StartAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        scheduler.Setup(s => s.StopAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var key = $"registration:{StartupJob.JobKey}";
        var source = new Mock<IScheduleStartupSource<SchemataJob, SchemataJobExecution>>(MockBehavior.Strict);
        source.Setup(s => s.ListAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken _) => SingleDeclarationAsync(new ScheduleDeclaration<SchemataJob>(
                new SchemataJob { Key = key, JobKey = StartupJob.JobKey, State = JobState.Active },
                new Dictionary<string, string?> { ["report"] = "daily" })));

        var store = EmptyStore().Object;
        StartupContext? declarationContext = null;
        await using var services = new ServiceCollection()
            .AddSingleton<IJobExecutionStore<SchemataJob, SchemataJobExecution>>(store)
            .AddScoped(_ => new StartupContext())
            .AddScoped(provider => {
                declarationContext = provider.GetRequiredService<StartupContext>();
                return source.Object;
            })
            .BuildServiceProvider(validateScopes: true);

        var options = new SchemataSchedulingOptions {
            Jobs = { new(typeof(StartupJob), new PeriodicSchedule(TimeSpan.FromMinutes(17))) },
        };
        var initializer = new SchedulingInitializer<SchemataJob, SchemataJobExecution>(
            scheduler.Object, Options.Create(options), services, new DefaultScheduledJobRegistry());

        var startup = initializer.StartAsync(CancellationToken.None);
        try {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(startup.IsCompleted);
        } finally {
            release.SetResult();
        }
        await startup.WaitAsync(TimeSpan.FromSeconds(5));

        var entry = Assert.Single(scheduled);
        Assert.Same(declarationContext, entry.Context);
        Assert.Equal(key, entry.Job.Key);
        Assert.Equal("daily", entry.Vars!["report"]);
        await initializer.StopAsync(CancellationToken.None);

        var expectedFailure = new InvalidOperationException("bad startup declaration");
        var failingSource   = new Mock<IScheduleStartupSource<SchemataJob, SchemataJobExecution>>(MockBehavior.Strict);
        failingSource.Setup(s => s.ListAsync(It.IsAny<CancellationToken>())).Throws(expectedFailure);
        await using var failingServices = new ServiceCollection()
            .AddSingleton<IJobExecutionStore<SchemataJob, SchemataJobExecution>>(store)
            .AddScoped(_ => failingSource.Object)
            .BuildServiceProvider();
        var failingInit = new SchedulingInitializer<SchemataJob, SchemataJobExecution>(
            scheduler.Object, Options.Create(new SchemataSchedulingOptions()), failingServices, new DefaultScheduledJobRegistry());

        var actualFailure = await Assert.ThrowsAsync<InvalidOperationException>(() => failingInit.StartAsync(CancellationToken.None));
        Assert.Same(expectedFailure, actualFailure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Startup_Consumes_Both_Name_Aliases_Of_A_Slot_Without_Resubmitting(bool persisted) {
        var due = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var uid = Guid.NewGuid();
        var first = new SchemataJob {
            Key = "daily", Name = "run", JobKey = "probe", State = JobState.Active,
            ScheduleType = ScheduleType.OneTime, NextRunTime = due,
        };
        var existing = new SchemataJob {
            Uid = uid, Key = "daily", Name = "run", CanonicalName = "jobs/run", JobKey = "probe", State = JobState.Active,
            ScheduleType = ScheduleType.OneTime, NextRunTime = due,
        };
        var vars = new Dictionary<string, string?>();
        var declarations = new ScheduleDeclaration<SchemataJob>[] {
            new(first, vars),
            new(new SchemataJob { Name = "run", ArgsJson = "wrong winner" }, vars),
            new(new SchemataJob { CanonicalName = "jobs/run", ArgsJson = "wrong winner" }, vars),
        };
        var source = new Mock<IScheduleStartupSource<SchemataJob, SchemataJobExecution>>();
        source.Setup(s => s.ListAsync(It.IsAny<CancellationToken>())).Returns(ListDeclarations());
        var store = new Mock<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
        store.Setup(s => s.ListActiveJobsAsync(It.IsAny<CancellationToken>())).Returns(ToAsyncJobs(persisted ? [existing] : []));
        await using var services = WithScopeBinding()
            .AddSingleton(store.Object).AddScoped(_ => source.Object).BuildServiceProvider();
        var selected = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>(MockBehavior.Strict);
        selected.Setup(s => s.StartAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        if (persisted) {
            selected.Setup(s => s.RescheduleAsync(existing, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        } else {
            selected.Setup(s => s.ScheduleAsync(first, vars, It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>(), null))
                .Callback(() => {
                    first.Uid = uid;
                    first.CanonicalName = "jobs/run";
                }).Returns(Task.CompletedTask);
        }
        var initializer = new SchedulingInitializer<SchemataJob, SchemataJobExecution>(
            selected.Object, Options.Create(new SchemataSchedulingOptions()), services, new DefaultScheduledJobRegistry());
        await initializer.StartAsync(default);

        selected.Verify(s => s.RescheduleAsync(existing, It.IsAny<CancellationToken>()), persisted ? Times.Once() : Times.Never());
        selected.Verify(s => s.ScheduleAsync(first, vars, It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>(), null),
            persisted ? Times.Never() : Times.Once());

        async IAsyncEnumerable<ScheduleDeclaration<SchemataJob>> ListDeclarations() {
            foreach (var declaration in declarations) yield return declaration;
            await Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Start_And_Stop_The_Scheduler_Without_Submitting_An_Empty_Schedule() {
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>(MockBehavior.Strict);
        scheduler.Setup(s => s.StartAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        scheduler.Setup(s => s.StopAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        await using var services = new ServiceCollection().AddSingleton(EmptyStore().Object).BuildServiceProvider();
        var initializer = new SchedulingInitializer<SchemataJob, SchemataJobExecution>(
            scheduler.Object, Options.Create(new SchemataSchedulingOptions()), services, new DefaultScheduledJobRegistry());

        await initializer.StartAsync(default);
        await initializer.StopAsync(default);

        scheduler.Verify(s => s.StartAsync(It.IsAny<CancellationToken>()), Times.Once);
        scheduler.Verify(s => s.StopAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Sweep_Orphans_Through_The_Selected_Store_Without_A_Repository() {
        var store = EmptyStore();
        await using var services = new ServiceCollection().AddSingleton(store.Object).BuildServiceProvider();
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>();
        var now = DateTimeOffset.UnixEpoch.AddHours(1);
        var clock = new Mock<TimeProvider>();
        clock.Setup(t => t.GetUtcNow()).Returns(now);
        var initializer = new SchedulingInitializer<SchemataJob, SchemataJobExecution>(
            scheduler.Object, Options.Create(new SchemataSchedulingOptions()), services, new DefaultScheduledJobRegistry(), time: clock.Object);

        await initializer.StartAsync(default);

        store.Verify(s => s.FailOrphanedRunningAsync(now.UtcDateTime, It.IsAny<CancellationToken>()), Times.Once);
    }

    private static async IAsyncEnumerable<ScheduleDeclaration<SchemataJob>> SingleDeclarationAsync(ScheduleDeclaration<SchemataJob> item) {
        yield return item;
        await Task.Yield();
    }

    private static async IAsyncEnumerable<SchemataJob> ToAsyncJobs(IEnumerable<SchemataJob> jobs) {
        foreach (var job in jobs) {
            yield return job;
            await Task.CompletedTask;
        }
    }

    private static Mock<IJobExecutionStore<SchemataJob, SchemataJobExecution>> EmptyStore() {
        var store = new Mock<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
        store.Setup(s => s.ListActiveJobsAsync(It.IsAny<CancellationToken>())).Returns(ToAsyncJobs([]));
        return store;
    }

    private static IServiceCollection WithScopeBinding() {
        var scopes = new Mock<IMessageExecutionScopeFactory>();
        scopes.Setup(s => s.BindToCurrentScope(It.IsAny<IServiceProvider>(), It.IsAny<MessageContext>()))
            .Returns((IServiceProvider _, MessageContext context) => context);
        return new ServiceCollection().AddSingleton(scopes.Object);
    }

    private sealed class StartupContext { }

    [ScheduledJob(JobKey)]
    private sealed class StartupJob : IScheduledJob
    {
        public const string JobKey = "schemata.tests.declared";

        public Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) => Task.CompletedTask;
    }
}
