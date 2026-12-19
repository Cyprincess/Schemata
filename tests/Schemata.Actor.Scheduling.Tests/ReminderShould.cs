using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Actor.Foundation;
using Schemata.Actor.Scheduling.Features;
using Schemata.Actor.Scheduling.Runtime;
using Schemata.Actor.Scheduling.Tests.Fixtures;
using Schemata.Actor.Skeleton;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Core.Building;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Actor.Scheduling.Tests;

/// <summary>
///     Exercises the reminder pipeline end to end against a real <see cref="EfCoreRepository{TContext,TEntity}" />
///     over an in-memory SQLite database and the real <see cref="IScheduler" /> timer, proving the
///     bridge works with a genuinely durable schedule rather than a manually-driven dispatch pass.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ReminderShould
{
    [Fact]
    public async Task ScheduleAsync_OneTimeReminder_DeliversPayloadToTheTargetActor() {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        await using var root = await BuildHostAsync(connection);

        var scheduler = root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        await scheduler.StartAsync(CancellationToken.None);

        var dispatcher = root.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
        await dispatcher.StartAsync(CancellationToken.None);

        try {
            var reminders = root.GetRequiredService<IActorReminders>();
            var target    = new ActorId("recorder", "reminder-1");
            var payload   = new ReminderPayload("wake up");

            await reminders.ScheduleAsync(target, payload, TimeSpan.FromMilliseconds(500), "welcome", CancellationToken.None);

            var system = root.GetRequiredService<IActorSystem>();
            var actor  = await system.GetAsync(target);

            ReminderPayload? received = null;
            // Generous budget: the assertion below is the correctness check; the deadline only
            // bounds how long a slow CI runner may take to materialize and dispatch the row.
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (received is null && DateTime.UtcNow < deadline) {
                received = await actor.AskAsync<GetReceived, ReminderPayload?>(root, new());
                if (received is null) {
                    await Task.Delay(TimeSpan.FromMilliseconds(50));
                }
            }

            Assert.Equal(payload, received);
        } finally {
            await dispatcher.StopAsync(CancellationToken.None);
            await scheduler.StopAsync(CancellationToken.None);
            await root.GetRequiredService<IActorSystemLifetime>().ShutdownAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Update_And_Cancel_Only_The_Matching_Reminder_With_Consumer_Names() {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await using var root = await BuildHostAsync(connection);
        var scheduler = root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        await scheduler.StartAsync(CancellationToken.None);
        try {
            var reminders = root.GetRequiredService<IActorReminders>();
            var target = new ActorId("recorder", "a-b");
            var otherTarget = new ActorId("recorder", "a");
            await reminders.ScheduleAsync(target, new ReminderPayload("first"), TimeSpan.FromHours(1), "c");
            await reminders.ScheduleAsync(otherTarget, new ReminderPayload("other"), TimeSpan.FromHours(1), "b-c");

            Guid original;
            string? originalName;
            await using (var scope = root.CreateAsyncScope()) {
                var database = scope.ServiceProvider.GetRequiredService<TestDbContext>();
                var jobs = await database.Jobs.AsNoTracking().ToListAsync();
                Assert.Equal(2, jobs.Count);
                var job = Assert.Single(jobs, job => job.Variables!["actorKey"] == target.Key);
                original = job.Uid;
                originalName = job.Name;
                Assert.Equal($"consumer-{job.Uid:N}", job.Name);
                Assert.Equal(new ActorReminderKey(target.Type, target.Key, "c"),
                    JsonSerializer.Deserialize<ActorReminderKey>(job.Key!["actor-reminder:".Length..]));
            }

            var replacement = new ReminderPayload("replacement");
            var reminder = await reminders.ScheduleAsync(target, replacement, TimeSpan.FromHours(2), "c");
            await using (var snapshotScope = root.CreateAsyncScope()) {
                var database = snapshotScope.ServiceProvider.GetRequiredService<TestDbContext>();
                var job = await database.Jobs.AsNoTracking().SingleAsync(row => row.Uid == original);
                var pending = await database.Executions.AsNoTracking().SingleAsync(row => row.Job == job.CanonicalName && row.State == ExecutionState.Pending);
                Assert.Equal(job.NextRunTime, pending.StartTime);
                Assert.Equal(job.ScheduleVersion, pending.ScheduleVersion);
                Assert.Equal(replacement, JsonSerializer.Deserialize<ReminderPayload>(pending.Variables!["payloadJson"]!, SchemataJson.Default));
                Assert.Contains(await database.Executions.AsNoTracking().ToListAsync(), row => row.Job == job.CanonicalName && row.State == ExecutionState.Cancelled);
            }
            await reminders.CancelAsync(reminder);

            await using var verifyScope = root.CreateAsyncScope();
            var verify = verifyScope.ServiceProvider.GetRequiredService<TestDbContext>();
            var persisted = await verify.Jobs.AsNoTracking().ToListAsync();
            Assert.Equal(2, persisted.Count);
            var updated = Assert.Single(persisted, job => job.Uid == original);
            Assert.Equal(originalName, updated.Name);
            Assert.Equal(JobState.Paused, updated.State);
            Assert.Equal(replacement, JsonSerializer.Deserialize<ReminderPayload>(updated.Variables!["payloadJson"]!, SchemataJson.Default));
            var other = Assert.Single(persisted, job => job.Uid != original);
            Assert.Equal(JobState.Active, other.State);
            var executions = await verify.Executions.AsNoTracking().ToListAsync();
            Assert.DoesNotContain(executions, execution => execution.Job == updated.CanonicalName
                                                       && execution.State == ExecutionState.Pending);
            Assert.Contains(executions, execution => execution.Job == other.CanonicalName
                                                  && execution.State == ExecutionState.Pending);
        } finally {
            await scheduler.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Cancel_A_Fired_Reminder_Preserves_Completed_Until_Explicit_Replacement() {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await using var root = await BuildHostAsync(connection);
        var scheduler = root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        await scheduler.StartAsync(CancellationToken.None);
        try {
            var reminders = root.GetRequiredService<IActorReminders>();
            var target = new ActorId("recorder", "terminal");
            var reminder = await reminders.ScheduleAsync(target, new ReminderPayload("fire"), TimeSpan.Zero, "welcome");
            await root.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>().DispatchPendingAsync(CancellationToken.None);
            Guid version;
            await using (var scope = root.CreateAsyncScope()) {
                var job = await scope.ServiceProvider.GetRequiredService<TestDbContext>().Jobs.AsNoTracking().SingleAsync();
                Assert.Equal(JobState.Completed, job.State);
                version = job.ScheduleVersion;
            }
            await reminders.CancelAsync(reminder);
            await using (var scope = root.CreateAsyncScope()) {
                var job = await scope.ServiceProvider.GetRequiredService<TestDbContext>().Jobs.AsNoTracking().SingleAsync();
                Assert.Equal(JobState.Completed, job.State);
                Assert.Equal(version, job.ScheduleVersion);
            }
            await reminders.ScheduleAsync(target, new ReminderPayload("replace"), TimeSpan.FromHours(1), "welcome");
            await using var replaced = root.CreateAsyncScope();
            var current = await replaced.ServiceProvider.GetRequiredService<TestDbContext>().Jobs.AsNoTracking().SingleAsync();
            Assert.Equal(JobState.Active, current.State);
            Assert.NotEqual(version, current.ScheduleVersion);
        } finally {
            await scheduler.StopAsync(CancellationToken.None);
            await root.GetRequiredService<IActorSystemLifetime>().ShutdownAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Reject_Reminder_Without_Consumer_Name_Advisor() {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await using var root = await BuildHostAsync(connection, nameAdvisors: false);
        var scheduler = root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        await scheduler.StartAsync(CancellationToken.None);
        try {
            var reminders = root.GetRequiredService<IActorReminders>();
            await Assert.ThrowsAsync<ValidationException>(() => reminders.ScheduleAsync(
                new("recorder", "unnamed"), new ReminderPayload("missing"), TimeSpan.FromHours(1), "welcome"));
            await using var scope = root.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            Assert.Empty(await database.Jobs.ToListAsync());
            Assert.Empty(await database.Executions.ToListAsync());
        } finally {
            await scheduler.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Rejected_Reminder_Write_Does_Not_Return_A_Handle_Or_Replace_The_Timer() {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var veto = new ReminderWriteVeto();
        await using var root = await BuildHostAsync(connection, veto: veto);
        var scheduler = root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        await scheduler.StartAsync(default);
        var reminders = root.GetRequiredService<IActorReminders>();
        var actor = new ActorId("recorder", "veto");
        try {
            veto.Enabled = true;
            await Assert.ThrowsAsync<FailedPreconditionException>(() => reminders.ScheduleAsync(
                actor, new ReminderPayload("rejected"), TimeSpan.FromHours(1), "welcome"));

            veto.Enabled = false;
            var original = await reminders.ScheduleAsync(actor, new ReminderPayload("original"), TimeSpan.FromHours(1), "welcome");
            veto.Enabled = true;
            await Assert.ThrowsAsync<FailedPreconditionException>(() => reminders.ScheduleAsync(
                actor, new ReminderPayload("replacement"), TimeSpan.FromHours(2), "welcome"));
            await Assert.ThrowsAsync<FailedPreconditionException>(() => reminders.CancelAsync(original));

            await using var scope = root.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            var job = Assert.Single(await database.Jobs.AsNoTracking().ToListAsync());
            var execution = Assert.Single(await database.Executions.AsNoTracking().ToListAsync());
            Assert.Equal(JobState.Active, job.State);
            Assert.Equal(ExecutionState.Pending, execution.State);
            Assert.Equal(new ReminderPayload("original"),
                JsonSerializer.Deserialize<ReminderPayload>(execution.Variables!["payloadJson"]!, SchemataJson.Default));
        } finally {
            await scheduler.StopAsync(default);
        }
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Bridge_Without_A_Scheduler_Rejects_Schedule_And_Cancel() {
        var services = new ServiceCollection();
        new SchemataActorSchedulingFeature<SchemataJob, SchemataJobExecution>().ConfigureServices(
            services, new(), new(), new ConfigurationBuilder().Build(), null!);
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var reminders = scope.ServiceProvider.GetRequiredService<IActorReminders>();
        var actor = new ActorId("recorder", "missing-scheduler");

        await Assert.ThrowsAsync<FailedPreconditionException>(() =>
            reminders.ScheduleAsync(actor, new ReminderPayload("never"), TimeSpan.Zero, "reminder"));
        await Assert.ThrowsAsync<FailedPreconditionException>(() => reminders.CancelAsync(new(actor, "reminder")));
    }

    private sealed class ReminderWriteVeto : IRepositoryAddAdvisor<SchemataJob>, IRepositoryUpdateAdvisor<SchemataJob>
    {
        internal bool Enabled { get; set; }
        public int Order => 50_000_000;

        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataJob> repository,
            SchemataJob entity, MutationOptions options, CancellationToken ct) =>
            Task.FromResult(Enabled ? AdviseResult.Handle : AdviseResult.Continue);
    }

    private static async Task<ServiceProvider> BuildHostAsync(SqliteConnection connection, bool nameAdvisors = true,
        ReminderWriteVeto? veto = null) {
        var services = new ServiceCollection();
        services.AddDbContextFactory<TestDbContext>(options => options
                     .UseSqlite(connection)
                     .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataJob, EfCoreRepository<TestDbContext, SchemataJob>>();
        services.AddRepository<SchemataJobExecution, EfCoreRepository<TestDbContext, SchemataJobExecution>>();
        var registry = new ResourceRegistry();
        registry.Add(new(typeof(SchemataJob)), []);
        registry.Add(new(typeof(SchemataJobExecution)), []);
        services.TryAddSingleton(registry);
        services.TryAddSingleton<IResourceTypeResolver, DefaultResourceTypeResolver>();
        if (nameAdvisors) {
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJob>, SchedulingNameAdvisor<SchemataJob>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJobExecution>, SchedulingNameAdvisor<SchemataJobExecution>>());
        }
        if (veto is not null) {
            services.AddSingleton<IRepositoryAddAdvisor<SchemataJob>>(veto);
            services.AddSingleton<IRepositoryUpdateAdvisor<SchemataJob>>(veto);
        }
        services.AddSchemataScheduling();
        services.AddSchemataSchedulingRepositoryStore();
        var actorBuilder = new SchemataActorBuilder(new(), services);
        actorBuilder.Register<RecordingActor>("recorder");
        services.AddSchemataActor();
        new SchemataActorSchedulingFeature<SchemataJob, SchemataJobExecution>().ConfigureServices(
            services, new(), new(), new ConfigurationBuilder().Build(), null!);
        var root = services.BuildServiceProvider();
        await using (var scope = root.CreateAsyncScope()) {
            await scope.ServiceProvider.GetRequiredService<TestDbContext>().Database.EnsureCreatedAsync();
        }
        var jobRegistry = root.GetRequiredService<IScheduledJobRegistry>();
        var options = root.GetRequiredService<IOptions<SchemataSchedulingOptions>>();
        jobRegistry.RegisterAll(options.Value.Jobs.Select(job => job.JobType));
        return root;
    }
}
