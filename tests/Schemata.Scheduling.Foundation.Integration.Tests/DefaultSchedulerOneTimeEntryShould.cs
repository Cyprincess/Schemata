using System;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Foundation.Handlers;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

/// <summary>
///     One-time scheduler entries leave the registry once the fire they own is delivered;
///     recurring entries stay resident so re-arms inherit their missed-fire count, and a stale
///     timer callback never retires a replacement generation.
/// </summary>
public class DefaultSchedulerOneTimeEntryShould
{
    [Fact]
    public async Task Completed_One_Time_Entry_Is_Not_Retained_After_Its_Signal() {
        var harness = CreateHarness();
        await using var provider = harness.Provider;
        await harness.Scheduler.StartAsync(CancellationToken.None);

        await harness.RefreshAsync(new SchemataJob {
            CanonicalName = "jobs/once",
            JobKey        = "once",
            ScheduleType  = ScheduleType.OneTime,
            State         = JobState.Active,
            NextRunTime   = DateTime.UnixEpoch.AddMinutes(-1),
        });

        Assert.Equal(0, harness.Scheduler.EntryCount);
    }

    [Fact]
    public async Task Recurring_Entry_Remains_Armed_After_Its_Signal() {
        var harness = CreateHarness();
        await using var provider = harness.Provider;
        await harness.Scheduler.StartAsync(CancellationToken.None);

        await harness.RefreshAsync(new SchemataJob {
            CanonicalName  = "jobs/nightly",
            JobKey         = "nightly",
            ScheduleType   = ScheduleType.Cron,
            CronExpression = "0 0 1 * *",
            State          = JobState.Active,
            NextRunTime    = DateTime.UnixEpoch.AddMinutes(-1),
        });

        Assert.Equal(1, harness.Scheduler.EntryCount);
        await harness.Scheduler.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Future_One_Time_Entry_Is_Released_When_Its_Timer_Fires() {
        var now = DateTimeOffset.UnixEpoch;
        var clock = Clock(out var timers, () => now);
        var harness = CreateHarness(clock);
        await using var provider = harness.Provider;
        await harness.Scheduler.StartAsync(CancellationToken.None);

        await harness.RefreshAsync(new SchemataJob {
            CanonicalName = "jobs/later",
            JobKey        = "later",
            ScheduleType  = ScheduleType.OneTime,
            State         = JobState.Active,
            NextRunTime   = DateTime.UnixEpoch.AddMinutes(30),
        });
        Assert.Equal(1, harness.Scheduler.EntryCount);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var timer = await timers.ReadAsync(timeout.Token);
        now = now.AddMinutes(30);
        timer.Callback(timer.State);

        await WaitUntil(() => harness.Scheduler.EntryCount == 0);
        await harness.Scheduler.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Stale_Timer_Signal_Cannot_Retire_A_Replacement_Entry() {
        var now = DateTimeOffset.UnixEpoch;
        var clock = Clock(out var timers, () => now);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var deadline = TimeSpan.FromSeconds(5);
        var released = false;
        var passes = Channel.CreateUnbounded<DateTime>();
        var dispatcherClock = new Mock<TimeProvider>();
        dispatcherClock.Setup(t => t.GetUtcNow()).Returns(() => now);
        // Suppress periodic polling so only a notification can start another pass.
        dispatcherClock.Setup(t => t.CreateTimer(It.IsAny<TimerCallback>(), It.IsAny<object?>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>()))
                       .Returns(Mock.Of<ITimer>());
        var store = new Mock<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
        store.Setup(s => s.ListDueAsync(It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<(DateTime, Guid)?>(), It.IsAny<CancellationToken>()))
             .Returns((DateTime asOf, int _, (DateTime, Guid)? _, CancellationToken _) => {
                 passes.Writer.TryWrite(asOf);
                 return AsyncEnumerable.Empty<SchemataJobExecution>();
             });

        var harness = CreateHarness(clock, beforeSignal: () => {
            if (entered.TrySetResult()) released = release.Wait(deadline + deadline);
        }, configure: services => services.AddSingleton(store.Object).AddSingleton(dispatcherClock.Object));
        await using var provider = harness.Provider;
        var dispatcher = provider.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
        await harness.Scheduler.StartAsync(default);
        await dispatcher.StartAsync(default);
        try {
            using var timeout = new CancellationTokenSource(deadline + deadline + deadline);
            Assert.Equal(DateTime.UnixEpoch, await passes.Reader.ReadAsync(timeout.Token).AsTask().WaitAsync(deadline));
            var due = DateTime.UnixEpoch.AddHours(1);
            var initial = Task.Run(() => harness.RefreshAsync(new() {
                CanonicalName = "jobs/replace", ScheduleType = ScheduleType.OneTime,
                State = JobState.Active, NextRunTime = DateTime.UnixEpoch,
            }));
            Task<bool>? refresh = null;
            try {
                await entered.Task.WaitAsync(deadline);
                refresh = Task.Run(() => harness.RefreshAsync(new() {
                    CanonicalName = "jobs/replace", ScheduleType = ScheduleType.OneTime,
                    State = JobState.Active, NextRunTime = due,
                }));
                Assert.True(await refresh.WaitAsync(deadline));
            } finally {
                release.Set();
                await initial.WaitAsync(deadline);
                if (refresh is not null) await refresh.WaitAsync(deadline);
            }

            Assert.True(released, "The original callback must remain gated until the replacement is installed.");
            Assert.Equal(DateTime.UnixEpoch, await passes.Reader.ReadAsync(timeout.Token).AsTask().WaitAsync(deadline));
            var replacement = Assert.Single(harness.Scheduler.Entries.Values);
            Assert.Equal(due, replacement.Job.NextRunTime);

            var timer = await timers.ReadAsync(timeout.Token).AsTask().WaitAsync(deadline);
            now += TimeSpan.FromHours(1);
            timer.Callback(timer.State);
            Assert.Equal(due, await passes.Reader.ReadAsync(timeout.Token).AsTask().WaitAsync(deadline));
            await WaitUntil(() => harness.Scheduler.EntryCount == 0);
        } finally {
            await harness.Scheduler.StopAsync(default).WaitAsync(deadline);
            await dispatcher.StopAsync(default).WaitAsync(deadline);
        }
    }

    [Fact]
    public async Task Far_Future_Timer_Waits_For_Each_Chunk_And_Rearms_After_An_Early_Callback() {
        var now = DateTimeOffset.UnixEpoch;
        var windows = Channel.CreateUnbounded<(TimerCallback Callback, object? State, TimeSpan Delay)>();
        var clock = new Mock<TimeProvider>();
        clock.Setup(t => t.GetUtcNow()).Returns(() => now);
        clock.Setup(t => t.CreateTimer(It.IsAny<TimerCallback>(), It.IsAny<object?>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>()))
             .Returns<TimerCallback, object?, TimeSpan, TimeSpan>((callback, state, delay, _) => {
                 windows.Writer.TryWrite((callback, state, delay));
                 return Mock.Of<ITimer>();
             });
        var harness = CreateHarness(clock.Object);
        await using var provider = harness.Provider;
        await harness.Scheduler.StartAsync(default);

        var duration = TimeSpan.FromDays(70);
        await harness.RefreshAsync(new() {
            CanonicalName = "jobs/distant", State = JobState.Active, ScheduleType = ScheduleType.OneTime,
            NextRunTime = now.UtcDateTime.Add(duration),
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = await windows.Reader.ReadAsync(timeout.Token);
        Assert.Equal(TimeSpan.FromMilliseconds(uint.MaxValue - 1), first.Delay);
        now += first.Delay;
        first.Callback(first.State);

        var second = await windows.Reader.ReadAsync(timeout.Token);
        Assert.Equal(duration - first.Delay, second.Delay);
        Assert.Equal(1, harness.Scheduler.EntryCount);
        now += second.Delay - TimeSpan.FromTicks(1);
        second.Callback(second.State);
        var final = await windows.Reader.ReadAsync(timeout.Token);
        Assert.Equal(1, harness.Scheduler.EntryCount);
        now += final.Delay;
        final.Callback(final.State);
        await WaitUntil(() => harness.Scheduler.EntryCount == 0);
        await harness.Scheduler.StopAsync(default);
    }

    private static TimeProvider Clock(out ChannelReader<(TimerCallback Callback, object? State)> timers, Func<DateTimeOffset> now) {
        var pending = Channel.CreateUnbounded<(TimerCallback, object?)>();
        timers = pending.Reader;
        var clock = new Mock<TimeProvider>();
        clock.Setup(t => t.GetUtcNow()).Returns(now);
        clock.Setup(t => t.CreateTimer(It.IsAny<TimerCallback>(), It.IsAny<object?>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>()))
             .Returns<TimerCallback, object?, TimeSpan, TimeSpan>((callback, state, _, _) => {
                 pending.Writer.TryWrite((callback, state));
                 return Mock.Of<ITimer>();
             });
        return clock.Object;
    }

    private static (DefaultScheduler<SchemataJob, SchemataJobExecution> Scheduler, Func<SchemataJob, Task<bool>> RefreshAsync, ServiceProvider Provider) CreateHarness(
        TimeProvider? time = null, Action? beforeSignal = null, Action<IServiceCollection>? configure = null
    ) {
        SchemataJob? persisted = null;
        var jobs = new Mock<IRepository<SchemataJob>>();
        jobs.Setup(r => r.AnyAsync(It.IsAny<Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .Returns((Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>>? query, CancellationToken _, QueryOptions _) => {
                var rows = persisted is { } job ? new[] { job }.AsQueryable() : Enumerable.Empty<SchemataJob>().AsQueryable();
                return ValueTask.FromResult((query?.Invoke(rows) ?? rows).Any());
            });
        var registrations = new ServiceCollection().AddSingleton(jobs.Object).AddSchemataScheduling();
        configure?.Invoke(registrations);
        var services = registrations.BuildServiceProvider();
        IServiceProvider schedulerServices = services;
        if (beforeSignal is not null) {
            var gatedServices = new Mock<IServiceProvider>();
            gatedServices.Setup(value => value.GetService(It.IsAny<Type>())).Returns((Type type) => {
                if (type == typeof(JobExecutionDispatcher<SchemataJob, SchemataJobExecution>)) beforeSignal();
                return services.GetService(type);
            });
            schedulerServices = gatedServices.Object;
        }

        var scheduler = new DefaultScheduler<SchemataJob, SchemataJobExecution>(schedulerServices,
            services.GetRequiredService<IOptions<SchemataSchedulingOptions>>(), time: time ?? Clock(out _, () => DateTimeOffset.UnixEpoch));
        var support = new SchedulingHandlerSupport<SchemataJob, SchemataJobExecution>(scheduler);
        return (scheduler, RefreshAsync, services);

        Task<bool> RefreshAsync(SchemataJob job) {
            persisted = job;
            return support.RefreshTimerAsync(job);
        }
    }

    private static Task WaitUntil(Func<bool> completed) => Task.Run(() =>
        Assert.True(SpinWait.SpinUntil(completed, TimeSpan.FromSeconds(5)), "The timer did not retire."));
}
