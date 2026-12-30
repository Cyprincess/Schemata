using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Report.Foundation.Definitions;
using Schemata.Report.Foundation.Integration.Tests.Fixtures;
using Schemata.Report.Foundation.Jobs;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Advisors;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Enums;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Commands;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Report.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ReportDefinitionSelectionShould
{
    [Theory]
    [InlineData(Operations.Delete, false)]
    [InlineData(Operations.Expunge, false)]
    [InlineData(Operations.Delete, true)]
    [InlineData(Operations.Expunge, true)]
    public async Task Removing_The_Winning_Database_Definition_Restores_The_Next_Source(Operations removal, bool replacementStore) {
        var path = Path.Combine(Path.GetTempPath(), $"report-definition-{Guid.NewGuid():n}.db");
        try {
            var report = Definition("configured", 2, "stored_value");
            await using (var host = await ReportScheduleLifecycleHost.CreateAsync(configured: true, ReorderSources, path)) {
                await AssertScheduledAsync(host, "report:configured", 1);
                Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Create));
                await AssertScheduledAsync(host, "report:reports/configured", 2);
                await AssertOutputAsync(host, "configured", "stored_value");
            }

            await using (var host = await ReportScheduleLifecycleHost.CreateAsync(configured: true, Configure, path)) {
                await AssertScheduledAsync(host, "report:reports/configured", 2);
                Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, removal));
                await AssertNoPendingAsync(host, "report:reports/configured");
                await AssertScheduledAsync(host, "report:configured", 1);
                await AssertOutputAsync(host, "configured", "value");
            }

            await using var restarted = await ReportScheduleLifecycleHost.CreateAsync(configured: true, Configure, path);
            var restored = await AssertScheduledAsync(restarted, "report:configured", 1);
            await ExecuteAndAssertSnapshotAsync(restarted, restored, "value");
        } finally {
            File.Delete(path);
        }

        void Configure(IServiceCollection services) {
            ReorderSources(services);
            if (replacementStore) services.AddSingleton<CompositeReportDefinitionStore>().AddScoped<IReportDefinitionStore, StartupStore>();
        }
    }

    [Fact]
    public async Task Ordinary_Delete_Of_A_Nonsoft_Definition_Restores_The_Next_Source() {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync<SchemataReport>(true, ReorderSources);
        var report = new SchemataReport {
            Name = "configured", Periodic = true, ScheduleKind = ReportScheduleKind.Periodic,
            IntervalTicks = TimeSpan.FromDays(2).Ticks, Definition = DefinitionJson("stored_value"),
        };
        Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Create));
        await AssertScheduledAsync(host, "report:reports/configured", 2);
        await AssertOutputAsync(host, "configured", "stored_value");

        Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Delete));

        await AssertNoPendingAsync(host, "report:reports/configured");
        var winner = await AssertScheduledAsync(host, "report:configured", 1);
        await ExecuteAndAssertSnapshotAsync(host, winner, "value");
    }

    [Fact]
    public async Task Update_Then_Expunge_In_One_Commit_Arms_Only_The_Fallback() {
        var path = Path.Combine(Path.GetTempPath(), $"report-expunged-batch-{Guid.NewGuid():n}.db");
        try {
            await using (var host = await ReportScheduleLifecycleHost.CreateAsync(true, ReorderSources, path)) {
                var report = Definition("configured", 2, "stored_value");
                Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Create));
                var initial = await AssertScheduledAsync(host, "report:reports/configured", 2);
                await using var scope = host.Services.CreateAsyncScope();
                var transaction = scope.ServiceProvider.GetRequiredService<IUnitOfWork<ScheduleDbContext>>();
                var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<ScheduleReport>>();
                report.IntervalTicks = TimeSpan.FromDays(3).Ticks;
                Assert.Equal(MutationResult.Applied, await mutation.UpdateAsync(report, transaction));
                Assert.Equal(MutationResult.Applied, await mutation.DeleteAsync(report, transaction, Operations.Expunge));
                await transaction.CommitAsync();

                await AssertPhysicallyRemovedAsync(host, initial);
            }

            await using var restarted = await ReportScheduleLifecycleHost.CreateAsync(true, ReorderSources, path);
            var winner = await AssertScheduledAsync(restarted, "report:configured", 1);
            await ExecuteAndAssertSnapshotAsync(restarted, winner, "value");
        } finally {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Update_Callback_Released_After_Later_Expunge_Does_Not_Rearm_Or_Disturb_Fallback() {
        var path = Path.Combine(Path.GetTempPath(), $"report-expunged-later-{Guid.NewGuid():n}.db");
        var barrier = new CallbackBarrier(Operations.Update);
        try {
            Guid version;
            await using (var host = await ReportScheduleLifecycleHost.CreateAsync(true, services => {
                ReorderSources(services);
                services.AddSingleton<IResourceMutationCommittedAdvisor<ScheduleReport>>(barrier);
            }, path)) {
                var report = Definition("configured", 2, "stored_value");
                Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Create));
                var initial = await AssertScheduledAsync(host, "report:reports/configured", 2);
                report.IntervalTicks = TimeSpan.FromDays(3).Ticks;
                var update = MutateAsync(host, report, Operations.Update);
                try {
                    await barrier.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Expunge));
                    var fallback = await AssertPhysicallyRemovedAsync(host, initial);
                    version = fallback.ScheduleVersion;
                    barrier.Release.TrySetResult();
                    Assert.Equal(MutationResult.Applied, await update);

                    var retained = await AssertPhysicallyRemovedAsync(host, initial);
                    Assert.Equal(version, retained.ScheduleVersion);
                    Assert.Equal(fallback.NextRunTime, retained.NextRunTime);
                } finally {
                    barrier.Release.TrySetResult();
                    await update;
                }
            }

            await using var restarted = await ReportScheduleLifecycleHost.CreateAsync(true, ReorderSources, path);
            var winner = await AssertScheduledAsync(restarted, "report:configured", 1);
            Assert.Equal(version, winner.ScheduleVersion);
            await ExecuteAndAssertSnapshotAsync(restarted, winner, "value");
        } finally {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Delayed_Scheduling_Write_Cannot_Rearm_A_Displaced_Definition(bool restoreFallback, bool initiallyPaused) {
        var slot = restoreFallback ? "report:configured" : "report:reports/configured";
        var days = restoreFallback ? 1 : 3;
        var barrier = new ScheduleBarrier(slot, days);
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(true, services => {
            ReorderSources(services);
            services.AddSingleton<IRequestPipelineAdvisor<ScheduleJobRequest<SchemataJob>, SchemataJob>>(barrier);
        });
        var report = Definition("configured", 2, "stored_value");
        Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Create));
        if (initiallyPaused) {
            var prior = await AssertScheduledAsync(host, "report:reports/configured", 2);
            await host.Services.GetRequiredService<IScheduler>().UnscheduleAsync(prior.CanonicalName!, CancellationToken.None);
        }
        barrier.Enabled = true;
        report.IntervalTicks = TimeSpan.FromDays(3).Ticks;
        var older = MutateAsync(host, report, restoreFallback ? Operations.Expunge : Operations.Update);
        try {
            await barrier.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            SchemataJob current;
            if (restoreFallback) {
                Assert.Equal(MutationResult.Applied, await MutateAsync(host, Definition("configured", 4, "new_value"), Operations.Create));
                current = await AssertScheduledAsync(host, "report:reports/configured", 4);
            } else {
                Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Expunge));
                current = await AssertScheduledAsync(host, "report:configured", 1);
            }

            barrier.Release.TrySetResult();
            Assert.Equal(MutationResult.Applied, await older);

            var retained = await AssertScheduledAsync(host, current.Key!, restoreFallback ? 4 : 1);
            Assert.Equal(current.ScheduleVersion, retained.ScheduleVersion);
            Assert.Equal(current.NextRunTime, retained.NextRunTime);
            await AssertNoPendingAsync(host, slot);
            await ExecuteAndAssertSnapshotAsync(host, retained, restoreFallback ? "new_value" : "value");
        } finally {
            barrier.Release.TrySetResult();
            await older;
        }
    }

    [Fact]
    public async Task A_Late_Arm_Leaves_The_Same_Cadence_Selected_By_A_Newer_Query() {
        const string slot = "report:reports/configured";
        var barrier = new ScheduleBarrier(slot, 3, afterWrite: true);
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(true, services => {
            ReorderSources(services);
            services.AddSingleton<IRequestPipelineAdvisor<ScheduleJobRequest<SchemataJob>, SchemataJob>>(barrier);
        });
        var report = Definition("configured", 2, "initial_value");
        Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Create));
        report.IntervalTicks = TimeSpan.FromDays(3).Ticks;
        barrier.Enabled = true;
        var older = MutateAsync(host, report, Operations.Update);
        try {
            await barrier.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var installed = await AssertScheduledAsync(host, slot, 3);
            await using var scope = host.Services.CreateAsyncScope();
            var newer = await scope.ServiceProvider.GetRequiredService<ScheduleDbContext>()
                .Set<ScheduleReport>().AsNoTracking().SingleAsync();
            newer.Definition = DefinitionJson("new_value");
            Assert.Equal(MutationResult.Applied, await MutateAsync(host, newer, Operations.Update));

            barrier.Release.TrySetResult();
            Assert.Equal(MutationResult.Applied, await older);

            var retained = await AssertScheduledAsync(host, slot, 3);
            Assert.Equal(installed.ScheduleVersion, retained.ScheduleVersion);
            Assert.Equal(installed.NextRunTime, retained.NextRunTime);
            await ExecuteAndAssertSnapshotAsync(host, retained, "new_value");
        } finally {
            barrier.Release.TrySetResult();
            await older;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Late_Pause_Restores_The_Reactivated_Cadence_At_Its_Current_Progress(bool fireBeforePause) {
        const string slot = "report:reports/configured";
        var barrier = new UnscheduleBarrier();
        var clock = new ReportClock(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(true, services => {
            ReorderSources(services);
            services.AddScoped<Caller>();
            services.AddScoped<IMessageContextPropagator, CallerPropagator>();
            services.AddSingleton<IRequestPipelineAdvisor<UnscheduleJobRequest, Unit>>(barrier);
            services.AddSingleton<TimeProvider>(clock);
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var dispatcher = host.Services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
        await dispatcher.StopAsync(deadline.Token);
        var report = Definition("configured", 2, "initial_value");
        Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Create, "users/original"));
        var before = await AssertScheduledAsync(host, slot, 2);
        barrier.Target = before.CanonicalName;
        report.Periodic = false;
        var older = MutateAsync(host, report, Operations.Update, "users/pausing");
        try {
            await barrier.Gate.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await using var scope = host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
            var newer = await db.Set<ScheduleReport>().AsNoTracking().SingleAsync();
            newer.Periodic = true;
            newer.Definition = DefinitionJson("reactivated_value");
            Assert.Equal(MutationResult.Applied, await MutateAsync(host, newer, Operations.Update, "users/reactivating"));
            Assert.Equal(before.ScheduleVersion, (await AssertScheduledAsync(host, slot, 2)).ScheduleVersion);

            var firstDue = Assert.IsType<DateTime>(before.NextRunTime);
            var expectedDue = firstDue;
            if (fireBeforePause) {
                clock.SetUtcNow(firstDue);
                await dispatcher.DispatchPendingAsync(deadline.Token);
                expectedDue = firstDue.AddDays(2);
                var advanced = await AssertScheduledAsync(host, slot, 2);
                Assert.Equal(before.ScheduleVersion, advanced.ScheduleVersion);
                Assert.Equal(expectedDue, advanced.NextRunTime);
                await AssertSnapshotAsync(db, "reactivated_value");
            }

            barrier.Gate.Release.TrySetResult();
            Assert.Equal(MutationResult.Applied, await older);

            var after = await AssertScheduledAsync(host, slot, 2);
            Assert.Equal(expectedDue, after.NextRunTime);
            var pending = await db.Set<SchemataJobExecution>().AsNoTracking()
                .SingleAsync(row => row.Job == after.CanonicalName && row.State == ExecutionState.Pending);
            Assert.Equal("users/original", pending.MessageContext?.GetValueOrDefault(CallerPropagator.Key));
            if (fireBeforePause) {
                await dispatcher.DispatchPendingAsync(deadline.Token);
                await AssertSnapshotAsync(db, "reactivated_value");
            } else {
                await ExecuteAndAssertSnapshotAsync(host, after, "reactivated_value");
            }
        } finally {
            barrier.Gate.Release.TrySetResult();
            await older;
        }
    }

    [Fact]
    public async Task Delayed_First_Arm_Cannot_Leave_A_Schedule_For_A_Removed_Definition() {
        var barrier = new ScheduleBarrier("report:reports/never-armed", 2) { Enabled = true };
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(true, services =>
            services.AddSingleton<IRequestPipelineAdvisor<ScheduleJobRequest<SchemataJob>, SchemataJob>>(barrier));
        var report = Definition("never-armed", 2, "stored_value");
        var creation = MutateAsync(host, report, Operations.Create);
        try {
            await barrier.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Expunge));
            var fallback = await AssertScheduledAsync(host, "report:configured", 1);
            barrier.Release.TrySetResult();
            Assert.Equal(MutationResult.Applied, await creation);

            var retained = await AssertScheduledAsync(host, "report:configured", 1);
            Assert.Equal(fallback.ScheduleVersion, retained.ScheduleVersion);
            await using var scope = host.Services.CreateAsyncScope();
            var definitions = scope.ServiceProvider.GetRequiredService<IReportDefinitionStore>();
            Assert.Null(await definitions.ResolveAsync("never-armed"));
        } finally {
            barrier.Release.TrySetResult();
            await creation;
        }
    }

    [Fact]
    public async Task An_Earlier_Host_Sink_Can_Suppress_The_Default_Schedule_Update() {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(true, ReorderSources);
        var report = Definition("configured", 2, "stored_value");
        Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Create));
        var before = await AssertScheduledAsync(host, "report:reports/configured", 2);
        var previousStamp = report.Timestamp;

        await using (var scope = host.Services.CreateAsyncScope()) {
            var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<ScheduleReport>>();
            await using var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork<ScheduleDbContext>>();
            unit.AddCommitSink(int.MinValue, _ => {
                report.Timestamp = previousStamp;
                return Task.CompletedTask;
            });

            report.IntervalTicks = TimeSpan.FromDays(3).Ticks;
            report.Definition = DefinitionJson("new_value");
            Assert.Equal(MutationResult.Applied, await mutation.UpdateAsync(report, unit));
            await unit.CommitAsync();
        }

        var retained = await AssertScheduledAsync(host, "report:reports/configured", 2);
        Assert.Equal(before.ScheduleVersion, retained.ScheduleVersion);
        Assert.Equal(before.NextRunTime, retained.NextRunTime);
        await AssertOutputAsync(host, "configured", "new_value");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Superseded_Callback_Cannot_Arm_With_A_Different_Committers_Identity(bool replacementStore) {
        var first = new PauseGate();
        var second = new PauseGate();
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(true, services => {
            services.AddScoped<Caller>();
            services.AddScoped<IMessageContextPropagator, CallerPropagator>();
            if (replacementStore) services.AddSingleton<CompositeReportDefinitionStore>().AddScoped<IReportDefinitionStore, StartupStore>();
        });
        var report = Definition("identity", 2, "old_value");
        Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Create));
        report.IntervalTicks = TimeSpan.FromDays(3).Ticks;
        var older = CommitAsync(report, "users/older", first);
        Task? newer = null;
        try {
            await first.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            ScheduleReport current;
            await using (var scope = host.Services.CreateAsyncScope()) {
                current = await scope.ServiceProvider.GetRequiredService<ScheduleDbContext>()
                    .Set<ScheduleReport>().AsNoTracking().SingleAsync();
            }
            current.IntervalTicks = TimeSpan.FromDays(4).Ticks;
            current.Definition = DefinitionJson("new_value");
            newer = CommitAsync(current, "users/newer", second);
            await second.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            first.Release.TrySetResult();
            await older;
            var before = await AssertScheduledAsync(host, "report:reports/identity", 2, "report:configured");
            Assert.NotEqual("users/older", before.MessageContext?.GetValueOrDefault(CallerPropagator.Key));

            second.Release.TrySetResult();
            await newer;
            var after = await AssertScheduledAsync(host, "report:reports/identity", 4, "report:configured");
            Assert.Equal("users/newer", after.MessageContext?.GetValueOrDefault(CallerPropagator.Key));
            await using var check = host.Services.CreateAsyncScope();
            var db = check.ServiceProvider.GetRequiredService<ScheduleDbContext>();
            var occurrence = await db.Set<SchemataJobExecution>().AsNoTracking()
                .SingleAsync(row => row.Job == after.CanonicalName && row.State == ExecutionState.Pending);
            Assert.Equal("users/newer", occurrence.MessageContext?.GetValueOrDefault(CallerPropagator.Key));
        } finally {
            first.Release.TrySetResult();
            second.Release.TrySetResult();
            await older;
            if (newer is not null) await newer;
        }

        async Task CommitAsync(ScheduleReport entity, string identity, PauseGate gate) {
            await using var scope = host.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<Caller>().Identity = identity;
            await using var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork<ScheduleDbContext>>();
            unit.AddCommitSink(int.MinValue, gate.BlockAsync);
            var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<ScheduleReport>>();
            Assert.Equal(MutationResult.Applied, await mutation.UpdateAsync(entity, unit));
            await unit.CommitAsync();
        }
    }

    [Fact]
    public async Task A_Tombstone_Does_Not_Block_Or_Disarm_A_New_Owner_Of_The_Name() {
        var barrier = new CallbackBarrier(Operations.Delete);
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(true, services => {
            ReorderSources(services);
            services.AddSingleton<IResourceMutationCommittedAdvisor<ScheduleReport>>(barrier);
        });
        var old = Definition("configured", 2, "old_value");
        Assert.Equal(MutationResult.Applied, await MutateAsync(host, old, Operations.Create));
        var deletion = MutateAsync(host, old, Operations.Delete);
        try {
            await barrier.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var replacement = Definition("configured", 4, "new_value");
            Assert.Equal(MutationResult.Applied, await MutateAsync(host, replacement, Operations.Create));
            var winner = await AssertScheduledAsync(host, "report:reports/configured", 4);
            barrier.Release.TrySetResult();
            Assert.Equal(MutationResult.Applied, await deletion);

            var retained = await AssertScheduledAsync(host, "report:reports/configured", 4);
            Assert.Equal(winner.ScheduleVersion, retained.ScheduleVersion);
            await AssertOutputAsync(host, "configured", "new_value");

            Assert.Equal(MutationResult.Applied, await MutateAsync(host, replacement, Operations.Expunge));
            await using var scope = host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
            var tombstone = await db.Set<ScheduleReport>().AsNoTracking().SingleAsync();
            Assert.Equal(old.Uid, tombstone.Uid);
            Assert.NotNull(tombstone.DeleteTime);
            await AssertNoPendingAsync(host, "report:reports/configured");
            var fallback = await AssertScheduledAsync(host, "report:configured", 1);
            await ExecuteAndAssertSnapshotAsync(host, fallback, "value");
        } finally {
            barrier.Release.TrySetResult();
            await deletion;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unstamped_Replacement_Projection_Can_Arm_And_Update_A_Schedule(bool includeUid) {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(true, services =>
            services.AddScoped<IReportDefinitionStore>(services =>
                new ProjectingStore(services.GetRequiredService<IDbContextFactory<ScheduleDbContext>>(), includeUid)));
        var report = Definition("projected", 3, "stored_value");

        Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Create));
        var initial = await AssertScheduledAsync(host, "report:reports/projected", 3);

        report.IntervalTicks = TimeSpan.FromDays(4).Ticks;
        Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Update));

        var updated = await AssertScheduledAsync(host, "report:reports/projected", 4);
        Assert.NotEqual(initial.ScheduleVersion, updated.ScheduleVersion);
        await ExecuteAndAssertSnapshotAsync(host, updated, "canonical_value");
    }

    [Theory]
    [InlineData(true, "report:configured", 1, "value")]
    [InlineData(false, "report:reports/configured", 3, "replacement_value")]
    public async Task A_Shadowed_Create_Preserves_The_Selected_Replacement_Stores_Matching_Schedule(
        bool delegating, string slot, int days, string output
    ) {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(true, services => {
            services.AddScoped(_ => new Caller { Identity = "users/startup" });
            services.AddScoped<IMessageContextPropagator, CallerPropagator>();
            if (delegating) services.AddSingleton<CompositeReportDefinitionStore>().AddScoped<IReportDefinitionStore, StartupStore>();
            else services.AddScoped<IReportDefinitionStore, ReplacementStore>();
        });
        var initial = await AssertScheduledAsync(host, slot, days);
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
        var pending = await db.Set<SchemataJobExecution>().AsNoTracking()
            .SingleAsync(row => row.Job == initial.CanonicalName && row.State == ExecutionState.Pending);

        Assert.Equal(MutationResult.Applied, await MutateAsync(host, Definition("configured", days, "shadowed_value"),
            Operations.Create, "users/shadowed"));

        var retained = await AssertScheduledAsync(host, slot, days);
        Assert.Equal(initial.ScheduleVersion, retained.ScheduleVersion);
        Assert.Equal(initial.NextRunTime, retained.NextRunTime);
        var retainedPending = await db.Set<SchemataJobExecution>().AsNoTracking()
            .SingleAsync(row => row.Job == retained.CanonicalName && row.State == ExecutionState.Pending);
        Assert.Equal(pending.Uid, retainedPending.Uid);
        Assert.Equal("users/startup", retainedPending.MessageContext?.GetValueOrDefault(CallerPropagator.Key));
        await ExecuteAndAssertSnapshotAsync(host, retained, output);
    }

    [Fact]
    public async Task A_Delayed_Create_Preserves_The_Matching_Job_For_The_Current_Uidless_Projection() {
        var gate = new PauseGate();
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(true, static services => {
            services.AddScoped<Caller>();
            services.AddScoped<IMessageContextPropagator, CallerPropagator>();
            services.AddScoped<IReportDefinitionStore>(services =>
                new ProjectingStore(services.GetRequiredService<IDbContextFactory<ScheduleDbContext>>(), includeUid: false));
        });
        const string slot = "report:reports/projected";
        var old = Definition("projected", 4, "old_value");
        var first = MutateAsync(host, old, Operations.Create, "users/older", gate);
        try {
            await gate.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(MutationResult.Applied, await MutateAsync(host, old, Operations.Expunge, "users/expunging"));
            Assert.Equal(MutationResult.Applied, await MutateAsync(host, Definition("projected", 4, "new_value"),
                Operations.Create, "users/newer"));
            var current = await AssertScheduledAsync(host, slot, 4);
            await using var scope = host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
            var pending = await db.Set<SchemataJobExecution>().AsNoTracking()
                .SingleAsync(row => row.Job == current.CanonicalName && row.State == ExecutionState.Pending);

            gate.Release.TrySetResult();
            Assert.Equal(MutationResult.Applied, await first);

            var retained = await AssertScheduledAsync(host, slot, 4);
            Assert.Equal(current.ScheduleVersion, retained.ScheduleVersion);
            Assert.Equal(current.NextRunTime, retained.NextRunTime);
            var retainedPending = await db.Set<SchemataJobExecution>().AsNoTracking()
                .SingleAsync(row => row.Job == retained.CanonicalName && row.State == ExecutionState.Pending);
            Assert.Equal(pending.Uid, retainedPending.Uid);
            Assert.Equal("users/newer", retainedPending.MessageContext?.GetValueOrDefault(CallerPropagator.Key));
        } finally {
            gate.Release.TrySetResult();
            await first;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_Delayed_Expunge_Arms_A_Replacement_Projection_Only_When_Its_Identity_Is_Unknown(bool includeUid) {
        var expunging = new PauseGate();
        var creating = new PauseGate();
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(true, services => {
            services.AddScoped<Caller>();
            services.AddScoped<IMessageContextPropagator, CallerPropagator>();
            services.AddScoped<IReportDefinitionStore>(services =>
                new ProjectingStore(services.GetRequiredService<IDbContextFactory<ScheduleDbContext>>(), includeUid));
        });
        Assert.Equal(MutationResult.Applied, await MutateAsync(host, Definition("projected", 2, "old_value"), Operations.Create, "users/original"));
        await AssertScheduledAsync(host, "report:projected", 2);
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
        var old = await db.Set<ScheduleReport>().AsNoTracking().SingleAsync();
        var expunge = MutateAsync(host, old, Operations.Expunge, "users/expunging", expunging);
        Task<MutationResult>? create = null;
        try {
            await expunging.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            create = MutateAsync(host, Definition("projected", 4, "new_value"), Operations.Create, "users/creating", creating);
            await creating.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            expunging.Release.TrySetResult();
            Assert.Equal(MutationResult.Applied, await expunge);

            await AssertNoPendingAsync(host, "report:projected");
            SchemataJob? reconciled = null;
            if (includeUid) {
                Assert.False(await db.Set<SchemataJob>().AnyAsync(job => job.Key == "report:reports/projected" && job.State == JobState.Active));
            } else {
                reconciled = await AssertScheduledAsync(host, "report:reports/projected", 4);
            }

            creating.Release.TrySetResult();
            Assert.Equal(MutationResult.Applied, await create);

            var after = await AssertScheduledAsync(host, "report:reports/projected", 4);
            if (reconciled is not null) {
                Assert.Equal(reconciled.ScheduleVersion, after.ScheduleVersion);
                Assert.Equal(reconciled.NextRunTime, after.NextRunTime);
            }
            var pending = await db.Set<SchemataJobExecution>().AsNoTracking()
                .SingleAsync(row => row.Job == after.CanonicalName && row.State == ExecutionState.Pending);
            Assert.Equal(includeUid ? "users/creating" : "users/expunging",
                pending.MessageContext?.GetValueOrDefault(CallerPropagator.Key));
            await ExecuteAndAssertSnapshotAsync(host, after, "canonical_value");
        } finally {
            expunging.Release.TrySetResult();
            creating.Release.TrySetResult();
            await expunge;
            if (create is not null) await create;
        }
    }

    [Theory]
    [InlineData(true, "users/original")]
    [InlineData(false, "users/original")]
    [InlineData(false, "users/creating")]
    public async Task A_Recreated_Owner_Claims_The_Same_Cadence_Before_Or_After_A_Delayed_Pause(bool afterWrite, string originalCaller) {
        const string slot = "report:reports/identity";
        const string other = "report:configured";
        var barrier = new UnscheduleBarrier(afterWrite: afterWrite);
        var creating = new PauseGate();
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(true, services => {
            services.AddScoped<Caller>();
            services.AddScoped<IMessageContextPropagator, CallerPropagator>();
            services.AddSingleton<IRequestPipelineAdvisor<UnscheduleJobRequest, Unit>>(barrier);
        });
        var old = Definition("identity", 2, "old_value");
        Assert.Equal(MutationResult.Applied, await MutateAsync(host, old, Operations.Create, originalCaller));
        var before = await AssertScheduledAsync(host, slot, 2, other);
        barrier.Target = before.CanonicalName;
        var expunge = MutateAsync(host, old, Operations.Expunge, "users/expunging");
        Task<MutationResult>? create = null;
        try {
            await barrier.Gate.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var replacement = Definition("identity", 2, "new_value");
            create = MutateAsync(host, replacement, Operations.Create, "users/creating", creating);
            await creating.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));

            if (afterWrite) {
                barrier.Gate.Release.TrySetResult();
                Assert.Equal(MutationResult.Applied, await expunge);
                await AssertNoPendingAsync(host, slot);
            }

            creating.Release.TrySetResult();
            Assert.Equal(MutationResult.Applied, await create);
            var claimed = await AssertScheduledAsync(host, slot, 2, other);
            Assert.NotEqual(before.ScheduleVersion, claimed.ScheduleVersion);

            if (!afterWrite) {
                barrier.Gate.Release.TrySetResult();
                Assert.Equal(MutationResult.Applied, await expunge);
            }

            var after = await AssertScheduledAsync(host, slot, 2, other);
            Assert.Equal(claimed.ScheduleVersion, after.ScheduleVersion);
            Assert.Equal(claimed.NextRunTime, after.NextRunTime);
            await using var scope = host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
            var pending = await db.Set<SchemataJobExecution>().AsNoTracking()
                .SingleAsync(row => row.Job == after.CanonicalName && row.State == ExecutionState.Pending);
            Assert.Equal("users/creating", pending.MessageContext?.GetValueOrDefault(CallerPropagator.Key));
            await ExecuteAndAssertSnapshotAsync(host, after, "new_value");
        } finally {
            barrier.Gate.Release.TrySetResult();
            creating.Release.TrySetResult();
            await expunge;
            if (create is not null) await create;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replacement_Store_Retires_Its_Previous_Public_Slot_On_Definition_Change(bool remove) {
        var path = Path.Combine(Path.GetTempPath(), $"report-replacement-change-{Guid.NewGuid():n}.db");
        try {
            var report = Definition("configured", 2, "stored_value");
            await using (var original = await ReportScheduleLifecycleHost.CreateAsync(true, databasePath: path)) {
                Assert.Equal(MutationResult.Applied, await MutateAsync(original, report, Operations.Create));
            }

            await using var host = await ReportScheduleLifecycleHost.CreateAsync(true, databasePath: path,
                configure: static services => services.AddScoped<IReportDefinitionStore, ProjectingStore>());
            await AssertScheduledAsync(host, "report:configured", 2);
            await AssertOutputAsync(host, "configured", "public_value");

            report.IntervalTicks = TimeSpan.FromDays(4).Ticks;
            Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, remove ? Operations.Expunge : Operations.Update));

            await AssertNoPendingAsync(host, "report:configured");
            if (remove) {
                await using var scope = host.Services.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<IReportDefinitionStore>();
                Assert.Null(await store.ResolveAsync("configured"));
                var db = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
                Assert.Empty(await db.Set<SchemataJob>().Where(job => job.State == JobState.Active).ToListAsync());
            } else {
                var winner = await AssertScheduledAsync(host, "report:reports/configured", 4);
                await ExecuteAndAssertSnapshotAsync(host, winner, "canonical_value");
            }
        } finally {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Replacement_Store_Owns_Startup_And_Committed_Changes_Even_At_The_Same_Slot() {
        var path = Path.Combine(Path.GetTempPath(), $"report-replacement-{Guid.NewGuid():n}.db");
        try {
            var report = Definition("configured", 2, "stored_value");
            await using (var original = await ReportScheduleLifecycleHost.CreateAsync(configured: true, databasePath: path)) {
                Assert.Equal(MutationResult.Applied, await MutateAsync(original, report, Operations.Create));
                await AssertScheduledAsync(original, "report:configured", 1);
            }

            await using var host = await ReportScheduleLifecycleHost.CreateAsync(configured: true, databasePath: path,
                configure: static services => services.AddScoped<IReportDefinitionStore, ReplacementStore>());
            var selected = await AssertScheduledAsync(host, "report:reports/configured", 3);
            await AssertOutputAsync(host, "configured", "replacement_value");

            report.IntervalTicks = TimeSpan.FromDays(5).Ticks;
            Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Update));
            Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Expunge));
            var retained = await AssertScheduledAsync(host, "report:reports/configured", 3);
            Assert.Equal(selected.ScheduleVersion, retained.ScheduleVersion);
            Assert.Equal(selected.NextRunTime, retained.NextRunTime);
            await ExecuteAndAssertSnapshotAsync(host, retained, "replacement_value");
        } finally {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(Operations.Update)]
    [InlineData(Operations.Expunge)]
    public async Task Delayed_Callback_Cannot_Replace_Or_Pause_A_Newer_Committed_Schedule(Operations delayed) {
        var barrier = new CallbackBarrier(delayed);
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(configured: true,
            configure: services => services.AddSingleton<IResourceMutationCommittedAdvisor<ScheduleReport>>(barrier));
        var report = Definition("overlapping", 2, "stored_value");
        Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Create));
        var before = await AssertScheduledAsync(host, "report:reports/overlapping", 2, "report:configured");
        report.IntervalTicks = TimeSpan.FromDays(3).Ticks;
        var older = MutateAsync(host, report, delayed);
        try {
            await barrier.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await using var scope = host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
            var newer = delayed is Operations.Update
                ? await db.Set<ScheduleReport>().AsNoTracking().SingleAsync()
                : Definition("overlapping", 4, "new_value");
            newer.IntervalTicks = TimeSpan.FromDays(4).Ticks;
            newer.Definition = DefinitionJson("new_value");
            Assert.Equal(MutationResult.Applied, await MutateAsync(host, newer,
                delayed is Operations.Update ? Operations.Update : Operations.Create));
            var current = await AssertScheduledAsync(host, "report:reports/overlapping", 4, "report:configured");
            Assert.NotEqual(before.ScheduleVersion, current.ScheduleVersion);

            barrier.Release.TrySetResult();
            Assert.Equal(MutationResult.Applied, await older);

            var unchanged = await AssertScheduledAsync(host, "report:reports/overlapping", 4, "report:configured");
            Assert.Equal(current.ScheduleVersion, unchanged.ScheduleVersion);
            Assert.Equal(current.NextRunTime, unchanged.NextRunTime);
            await ExecuteAndAssertSnapshotAsync(host, unchanged, "new_value");
        } finally {
            barrier.Release.TrySetResult();
            await older;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Startup_Preserves_A_Schedule_Created_During_Definition_Enumeration(bool beforeEnumeration) {
        var path = Path.Combine(Path.GetTempPath(), $"report-start-snapshot-{Guid.NewGuid():n}.db");
        var barrier = new StartupStoreBarrier(beforeEnumeration);
        try {
            await using var writer = await ReportScheduleLifecycleHost.CreateAsync(true, databasePath: path);
            var startup = ReportScheduleLifecycleHost.CreateAsync(true, databasePath: path, configure: services => services
                .AddSingleton(barrier).AddSingleton<CompositeReportDefinitionStore>().AddScoped<IReportDefinitionStore, StartupStore>());
            try {
                await barrier.Gate.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(MutationResult.Applied, await MutateAsync(writer, Definition("late", 2, "late_value"), Operations.Create));
                var current = await AssertScheduledAsync(writer, "report:reports/late", 2, "report:configured");

                barrier.Gate.Release.TrySetResult();
                var host = await startup;
                var retained = await AssertScheduledAsync(host, "report:reports/late", 2, "report:configured");
                Assert.Equal(current.ScheduleVersion, retained.ScheduleVersion);
                await ExecuteAndAssertSnapshotAsync(host, retained, "late_value");
            } finally {
                barrier.Gate.Release.TrySetResult();
                await using var host = await startup;
            }
        } finally {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Yielded_Startup_Declaration_Yields_To_Newer_Report_Commit(bool expunge) {
        const string slot = "report:reports/configured";
        var path = Path.Combine(Path.GetTempPath(), $"report-start-declaration-{Guid.NewGuid():n}.db");
        try {
            await using var writer = await ReportScheduleLifecycleHost.CreateAsync(true, ReorderSources, path);
            var report = Definition("configured", 2, "old_value");
            report.Periodic = false;
            Assert.Equal(MutationResult.Applied, await MutateAsync(writer, report, Operations.Create));
            await using (var scope = writer.Services.CreateAsyncScope()) {
                var db = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
                var row = await db.Set<ScheduleReport>().SingleAsync();
                row.Periodic = true;
                await db.SaveChangesAsync();
            }

            var barrier = new ScheduleBarrier(slot, 2) { Enabled = true };
            var startup = ReportScheduleLifecycleHost.CreateAsync(true, services => {
                ReorderSources(services);
                services.AddSingleton<IRequestPipelineAdvisor<ScheduleJobRequest<SchemataJob>, SchemataJob>>(barrier);
            }, path);
            try {
                await barrier.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
                report.IntervalTicks = TimeSpan.FromDays(4).Ticks;
                report.Periodic = true;
                report.Definition = DefinitionJson("new_value");
                Assert.Equal(MutationResult.Applied, await MutateAsync(writer, report, expunge ? Operations.Expunge : Operations.Update));
                var expectedSlot = expunge ? "report:configured" : slot;
                var expectedDays = expunge ? 1 : 4;
                var winner = await AssertScheduledAsync(writer, expectedSlot, expectedDays);

                barrier.Release.TrySetResult();
                var host = await startup;
                var retained = await AssertScheduledAsync(host, expectedSlot, expectedDays);
                Assert.Equal(winner.ScheduleVersion, retained.ScheduleVersion);
                Assert.Equal(winner.NextRunTime, retained.NextRunTime);
                await ExecuteAndAssertSnapshotAsync(host, retained, expunge ? "value" : "new_value");
            } finally {
                barrier.Release.TrySetResult();
                await using var host = await startup;
            }
        } finally {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Startup_Cleanup_Cannot_Pause_A_Replaced_Job_Generation() {
        var path = Path.Combine(Path.GetTempPath(), $"report-start-cleanup-{Guid.NewGuid():n}.db");
        try {
            await using var writer = await ReportScheduleLifecycleHost.CreateAsync(true, databasePath: path);
            var orphan = Definition("orphan", 2, "initial_value");
            Assert.Equal(MutationResult.Applied, await MutateAsync(writer, orphan, Operations.Create));
            var obsolete = await AssertScheduledAsync(writer, "report:reports/orphan", 2, "report:configured");
            await using (var scope = writer.Services.CreateAsyncScope()) {
                var db = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
                db.Remove(await db.Set<ScheduleReport>().SingleAsync());
                await db.SaveChangesAsync();
            }

            var barrier = new UnscheduleBarrier(obsolete.CanonicalName!);
            var startup = ReportScheduleLifecycleHost.CreateAsync(true, databasePath: path, configure: services =>
                services.AddSingleton<IRequestPipelineAdvisor<UnscheduleJobRequest, Unit>>(barrier));
            try {
                await barrier.Gate.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(MutationResult.Applied, await MutateAsync(writer, Definition("orphan", 4, "replacement_value"), Operations.Create));
                var winner = await AssertScheduledAsync(writer, "report:reports/orphan", 4, "report:configured");

                barrier.Gate.Release.TrySetResult();
                var host = await startup;
                var retained = await AssertScheduledAsync(host, "report:reports/orphan", 4, "report:configured");
                Assert.NotEqual(obsolete.ScheduleVersion, retained.ScheduleVersion);
                Assert.Equal(winner.ScheduleVersion, retained.ScheduleVersion);
                Assert.Equal(winner.NextRunTime, retained.NextRunTime);
                await ExecuteAndAssertSnapshotAsync(host, retained, "replacement_value");
            } finally {
                barrier.Gate.Release.TrySetResult();
                await using var host = await startup;
            }
        } finally {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Restart_Preserves_Independent_Jobs_With_Overlapping_Report_Targets() {
        var path = Path.Combine(Path.GetTempPath(), $"report-independent-{Guid.NewGuid():n}.db");
        try {
            SchemataJob oneShot;
            SchemataJob arguments;
            await using (var host = await ReportScheduleLifecycleHost.CreateAsync(true, databasePath: path)) {
                var scheduler = host.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
                oneShot = new() {
                    Key = "report:manual-configured", JobKey = "schemata.report.generate", State = JobState.Active,
                    ScheduleType = ScheduleType.OneTime, NextRunTime = DateTime.UtcNow.AddDays(3),
                };
                arguments = new() {
                    Key = "report:arguments", JobKey = "schemata.report.generate", State = JobState.Active,
                    ScheduleType = ScheduleType.Periodic, IntervalTicks = TimeSpan.FromDays(4).Ticks,
                    NextRunTime = DateTime.UtcNow.AddDays(4), ArgsJson = """{"name":"manual-configured","persist":true}""",
                };
                await scheduler.ScheduleAsync(oneShot, new Dictionary<string, string?> { ["report"] = "manual-configured" }, CancellationToken.None);
                await scheduler.ScheduleAsync(arguments, new Dictionary<string, string?> { ["report"] = "arguments" }, CancellationToken.None);
            }

            await using var restarted = await ReportScheduleLifecycleHost.CreateAsync(true, databasePath: path);
            await using var scope = restarted.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
            var rows = await db.Set<SchemataJob>().AsNoTracking().ToListAsync();
            var generator = ActivatorUtilities.CreateInstance<ReportGenerationJob<ScheduleReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>(scope.ServiceProvider);
            foreach (var before in new[] { oneShot, arguments }) {
                var after = Assert.Single(rows, row => row.Key == before.Key);
                Assert.Equal(JobState.Active, after.State);
                Assert.Equal(before.ScheduleVersion, after.ScheduleVersion);
                var occurrence = await db.Set<SchemataJobExecution>().AsNoTracking()
                    .SingleAsync(row => row.Job == after.CanonicalName && row.State == ExecutionState.Pending);
                Assert.Equal(before.ScheduleVersion, occurrence.ScheduleVersion);
                Assert.Equal(before.NextRunTime, occurrence.StartTime);
                await generator.ExecuteAsync(new() {
                    Job = after.CanonicalName, JobKey = after.JobKey, ArgsJson = after.ArgsJson,
                    Variables = after.Variables!, Execution = occurrence, OccurrenceJob = after,
                }, new AdviceContext(scope.ServiceProvider), CancellationToken.None);
            }

            var snapshots = await db.Set<SchemataReportSnapshot>().AsNoTracking().ToListAsync();
            var oneShotSnapshot = Assert.Single(snapshots, row => row.RunKind == ReportRunKind.Scheduled);
            var argumentSnapshot = Assert.Single(snapshots, row => row.RunKind == ReportRunKind.ImmediatePersisted);
            Assert.Equal("manual-configured", oneShotSnapshot.Report);
            Assert.Equal("manual-configured", argumentSnapshot.Report);
            Assert.All(snapshots, row => Assert.Equal(SnapshotState.Succeeded, row.State));
        } finally {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_Claimed_Report_Occurrence_Cannot_Generate_From_An_Absent_Or_Nonperiodic_Definition(bool replace, bool cached) {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(true, services => {
            if (!cached) return;
            services.AddMemoryCacheProvider();
            new SchemataRepositoryBuilder(services).UseQueryCache();
        });
        var report = Definition("retired", 2, "stored_value");
        Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Create));
        var scheduled = await AssertScheduledAsync(host, "report:reports/retired", 2, "report:configured");
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<ScheduleDbContext>();
        var occurrence = await db.Set<SchemataJobExecution>().AsNoTracking().SingleAsync(row => row.Job == scheduled.CanonicalName);
        if (cached) {
            await AssertOutputAsync(host, "reports/retired", "stored_value");
            await AssertOutputAsync(host, "retired", "stored_value");
        }
        var row = await db.Set<ScheduleReport>().SingleAsync();
        db.Remove(row);
        await db.SaveChangesAsync();
        if (replace) {
            var replacement = Definition("retired", 4, "replacement_value");
            replacement.Uid = Guid.NewGuid();
            replacement.CanonicalName = "reports/retired";
            replacement.Periodic = false;
            db.Add(replacement);
            await db.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<FailedPreconditionException>(() => ExecuteAsync(services, scheduled, occurrence));
        Assert.Empty(await db.Set<SchemataReportSnapshot>().AsNoTracking().ToListAsync());
        if (cached) await AssertOutputAsync(host, "retired", "stored_value");
        else if (replace) await AssertOutputAsync(host, "retired", "replacement_value");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_Occurrence_Retired_During_Definition_Advice_Does_Not_Write_A_Snapshot(bool expunge) {
        var barrier = new DefinitionBarrier();
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(true, services =>
            services.AddSingleton<IReportDefinitionAdvisor>(barrier));
        var report = Definition("in-flight", 2, "stored_value");
        Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Create));
        var scheduled = await AssertScheduledAsync(host, "report:reports/in-flight", 2, "report:configured");
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
        var occurrence = await db.Set<SchemataJobExecution>().AsNoTracking().SingleAsync(row => row.Job == scheduled.CanonicalName);
        var run = ExecuteAsync(scope.ServiceProvider, scheduled, occurrence);
        try {
            await barrier.Gate.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            report.Periodic = false;
            Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, expunge ? Operations.Expunge : Operations.Update));
            await AssertNoPendingAsync(host, "report:reports/in-flight");
        } finally {
            barrier.Gate.Release.TrySetResult();
            await Assert.ThrowsAsync<FailedPreconditionException>(() => run);
        }
        Assert.Empty(await db.Set<SchemataReportSnapshot>().AsNoTracking().ToListAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Scheduled_Generation_Only_Invokes_The_Eligible_Program_Provider(bool shadowed, bool replacementStore) {
        var provider = new CountingProvider();
        int? callsAtAdvice = null;
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(true, services => {
            services.AddKeyedSingleton<IReportDefinitionProvider>("stored-program", provider)
                .AddSingleton<IReportDefinitionAdvisor>(new DefinitionObserver(_ => callsAtAdvice = provider.Calls));
            if (replacementStore) services.AddSingleton<CompositeReportDefinitionStore>().AddScoped<IReportDefinitionStore, StartupStore>();
        });
        var name = shadowed ? "configured" : "stored-program";
        var report = Definition(name, 2, "unused");
        report.SourceKind = ReportSourceKind.Program;
        report.Definition = null;
        report.Provider = "stored-program";
        Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Create));
        if (shadowed) {
            await host.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>().ScheduleAsync(
                new() {
                    Key = "report:reports/configured", JobKey = "schemata.report.generate", Subject = "reports/configured",
                    State = JobState.Active, ScheduleType = ScheduleType.Periodic, IntervalTicks = TimeSpan.FromDays(2).Ticks,
                    NextRunTime = DateTime.UtcNow.AddDays(2),
                },
                new Dictionary<string, string?> { ["report"] = "reports/configured" }, CancellationToken.None);
        }
        var scheduled = await AssertScheduledAsync(host, $"report:reports/{name}", 2, "report:configured");
        if (shadowed) {
            await using var scope = host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
            var occurrence = await db.Set<SchemataJobExecution>().AsNoTracking().SingleAsync(row => row.Job == scheduled.CanonicalName);
            await Assert.ThrowsAsync<FailedPreconditionException>(() => ExecuteAsync(scope.ServiceProvider, scheduled, occurrence));
            Assert.Empty(await db.Set<SchemataReportSnapshot>().AsNoTracking().ToListAsync());
            Assert.Equal(0, provider.Calls);
        } else {
            var callsBeforeOccurrence = provider.Calls;
            if (!replacementStore) Assert.Equal(0, callsBeforeOccurrence);
            await ExecuteAndAssertSnapshotAsync(host, scheduled, "program_value");
            Assert.Equal(callsBeforeOccurrence + 1, callsAtAdvice);
            Assert.Equal(callsBeforeOccurrence + (replacementStore ? 2 : 1), provider.Calls);
        }
    }

    [Fact]
    public async Task A_Replacement_Stores_Shadowed_Canonical_Occurrence_Is_Rejected_Before_Definition_Advice() {
        var observed = new List<(string? Name, string? CanonicalName, long? IntervalTicks)>();
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(true, services =>
            services.AddSingleton<CompositeReportDefinitionStore>().AddScoped<IReportDefinitionStore, StartupStore>()
                .AddSingleton<IReportDefinitionAdvisor>(new DefinitionObserver(definition =>
                    observed.Add((definition.Report?.Name, definition.Report?.CanonicalName, definition.Report?.IntervalTicks)))));
        var report = Definition("configured", 2, "shadowed_value");
        Assert.Equal(MutationResult.Applied, await MutateAsync(host, report, Operations.Create));
        var winner = await AssertScheduledAsync(host, "report:configured", 1);

        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var scheduler = services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        await scheduler.ScheduleAsync(new() {
            Key = "report:reports/configured", JobKey = "schemata.report.generate", Subject = "reports/configured",
            State = JobState.Active, ScheduleType = ScheduleType.Periodic, IntervalTicks = TimeSpan.FromDays(2).Ticks,
            NextRunTime = winner.NextRunTime,
        }, new Dictionary<string, string?> { ["report"] = "reports/configured" }, CancellationToken.None);
        var db = services.GetRequiredService<ScheduleDbContext>();
        var obsolete = await db.Set<SchemataJob>().AsNoTracking().SingleAsync(job => job.Key == "report:reports/configured");
        var occurrence = await db.Set<SchemataJobExecution>().AsNoTracking()
            .SingleAsync(row => row.Job == obsolete.CanonicalName && row.State == ExecutionState.Pending);

        await Assert.ThrowsAsync<FailedPreconditionException>(() => ExecuteAsync(services, obsolete, occurrence));

        Assert.Empty(observed);
        Assert.Empty(await db.Set<SchemataReportSnapshot>().AsNoTracking().ToListAsync());
        await ExecuteAndAssertSnapshotAsync(host, winner, "value");
        var selected = Assert.Single(observed);
        Assert.Equal("configured", selected.Name);
        Assert.Null(selected.CanonicalName);
        Assert.Equal(TimeSpan.FromDays(1).Ticks, selected.IntervalTicks);
        await AssertOutputAsync(host, "configured", "value");
    }

    [Fact]
    public async Task An_Unanchored_Host_Submission_Generates_Without_The_Report_Scheduling_Bridge() {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(true, installReportBridge: false);
        var scheduler = host.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        await scheduler.ScheduleAsync(new() {
            Key = "report:configured", JobKey = "schemata.report.generate", State = JobState.Active,
            ScheduleType = ScheduleType.Periodic, IntervalTicks = TimeSpan.FromDays(2).Ticks,
            NextRunTime = DateTime.UtcNow.AddDays(2),
        }, new Dictionary<string, string?> { ["report"] = "configured" }, CancellationToken.None);

        var occurrence = await AssertScheduledAsync(host, "report:configured", 2);
        await ExecuteAndAssertSnapshotAsync(host, occurrence, "value");
    }

    [Fact]
    public async Task An_Anchored_Host_Job_Keeps_Its_Occurrence_And_Generates_After_Restart() {
        var path = Path.Combine(Path.GetTempPath(), $"report-anchored-{Guid.NewGuid():n}.db");
        try {
            var due = DateTime.UtcNow.Date.AddDays(5);
            SchemataJob anchored = new() {
                Key = "report:configured", JobKey = "schemata.report.generate", State = JobState.Active,
                ScheduleType = ScheduleType.Periodic, IntervalTicks = TimeSpan.FromDays(2).Ticks, AnchorTime = due, NextRunTime = due,
            };
            await using (var host = await ReportScheduleLifecycleHost.CreateAsync(true, databasePath: path)) {
                await host.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>().ScheduleAsync(
                    anchored, new Dictionary<string, string?> { ["report"] = "configured" }, CancellationToken.None);
            }
            await using var restarted = await ReportScheduleLifecycleHost.CreateAsync(true, databasePath: path);
            var after = await AssertScheduledAsync(restarted, "report:configured", 2);
            Assert.Equal(due, after.AnchorTime);
            Assert.Equal(due, after.NextRunTime);
            Assert.Equal(anchored.ScheduleVersion, after.ScheduleVersion);
            await ExecuteAndAssertSnapshotAsync(restarted, after, "value");
        } finally {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Claimed_Host_One_Shot_Can_Generate_After_Its_Job_Is_Paused_Or_Replaced(bool replace) {
        var observer = new TriggerBarrier();
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(true, services =>
            services.AddSingleton<IJobLifecycleObserver>(observer));
        var scheduler = host.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var job = new SchemataJob {
            Key = "report:configured", JobKey = "schemata.report.generate", State = JobState.Active,
            ScheduleType = ScheduleType.OneTime, NextRunTime = DateTime.UtcNow.AddDays(3),
        };
        var variables = new Dictionary<string, string?> { ["report"] = "configured" };
        await scheduler.ScheduleAsync(job, variables, CancellationToken.None);
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
        var pending = await db.Set<SchemataJobExecution>().SingleAsync(row => row.Job == job.CanonicalName && row.State == ExecutionState.Pending);
        pending.StartTime = DateTime.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
        var dispatch = host.Services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>()
            .DispatchPendingAsync(CancellationToken.None);
        try {
            await observer.Gate.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (replace) {
                job.ScheduleType = ScheduleType.Periodic;
                job.IntervalTicks = TimeSpan.FromDays(1).Ticks;
                await scheduler.ScheduleAsync(job, variables, CancellationToken.None);
            } else {
                await scheduler.UnscheduleAsync(job.CanonicalName!, CancellationToken.None);
            }
        } finally {
            observer.Gate.Release.TrySetResult();
            await dispatch;
        }
        Assert.Equal(ExecutionState.Succeeded, await observer.Outcome.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        var snapshot = await db.Set<SchemataReportSnapshot>().AsNoTracking().SingleAsync();
        Assert.Equal(SnapshotState.Succeeded, snapshot.State);
        Assert.Equal("configured", snapshot.Report);
    }

    private static void ReorderSources(IServiceCollection services) {
        var configuration = services.Single(descriptor => descriptor.ImplementationType == typeof(ConfigurationReportDefinitionStore));
        services.Remove(configuration);
        services.Add(configuration);
    }

    private static async Task<SchemataJob> AssertPhysicallyRemovedAsync(ReportScheduleLifecycleHost host, SchemataJob initial) {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
        Assert.Empty(await db.Set<ScheduleReport>().AsNoTracking().ToListAsync());
        var retired = await db.Set<SchemataJob>().AsNoTracking().SingleAsync(job => job.Uid == initial.Uid);
        Assert.Equal(JobState.Paused, retired.State);
        Assert.Equal(initial.IntervalTicks, retired.IntervalTicks);
        var execution = await db.Set<SchemataJobExecution>().AsNoTracking().SingleAsync(row => row.Job == retired.CanonicalName);
        Assert.Equal(initial.ScheduleVersion, execution.ScheduleVersion);
        Assert.Equal(ExecutionState.Cancelled, execution.State);
        var fallback = await AssertScheduledAsync(host, "report:configured", 1);
        await AssertOutputAsync(host, "configured", "value");
        return fallback;
    }

    private static async Task AssertNoPendingAsync(ReportScheduleLifecycleHost host, string slot) {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
        var job = await db.Set<SchemataJob>().AsNoTracking().SingleAsync(job => job.Key == slot);
        Assert.Equal(JobState.Paused, job.State);
        Assert.False(await db.Set<SchemataJobExecution>().AnyAsync(row => row.Job == job.CanonicalName && row.State == ExecutionState.Pending));
    }

    private static ScheduleReport Definition(string name, int days, string column) => new() {
        Name = name,
        Periodic = true,
        ScheduleKind = ReportScheduleKind.Periodic,
        IntervalTicks = TimeSpan.FromDays(days).Ticks,
        Definition = DefinitionJson(column),
    };

    private static string DefinitionJson(string column) => $$"""
        {"sources":[{"alias":"c","name":"configuration-source"}],"selections":[{"field":"c.value","alias":"{{column}}"}]}
        """;

    private static QueryInsightRequest Query(string column) => new() {
        Sources = [new() { Alias = "c", Name = "configuration-source" }],
        Selections = [new() { Field = "c.value", Alias = column }],
    };

    private static async Task<MutationResult> MutateAsync<TReport>(
        ReportScheduleLifecycleHost host, TReport report, Operations operation, string? caller = null, PauseGate? gate = null
    ) where TReport : SchemataReport {
        await using var scope = host.Services.CreateAsyncScope();
        if (caller is not null) scope.ServiceProvider.GetRequiredService<Caller>().Identity = caller;
        var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<TReport>>();
        if (gate is null) return await StageAsync(null);

        await using var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork<ScheduleDbContext>>();
        unit.AddCommitSink(int.MinValue, gate.BlockAsync);
        var result = await StageAsync(unit);
        await unit.CommitAsync();
        return result;

        Task<MutationResult> StageAsync(IUnitOfWork? unit) => operation switch {
            Operations.Create => mutation.CreateAsync(report, unit),
            Operations.Update => mutation.UpdateAsync(report, unit),
            _ => mutation.DeleteAsync(report, unit, operation),
        };
    }

    private static async Task<SchemataJob> AssertScheduledAsync(ReportScheduleLifecycleHost host, string slot, int days, string? otherSlot = null) {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
        var active = await db.Set<SchemataJob>().AsNoTracking().Where(job => job.State == JobState.Active).ToListAsync();
        var expected = otherSlot is null ? new[] { slot } : new[] { otherSlot, slot };
        Assert.Equal(expected.Order(StringComparer.Ordinal), active.Select(job => job.Key).Order(StringComparer.Ordinal));
        var scheduled = Assert.Single(active, job => job.Key == slot);
        Assert.Equal("schemata.report.generate", scheduled.JobKey);
        Assert.Equal(TimeSpan.FromDays(days).Ticks, scheduled.IntervalTicks);
        var pending = await db.Set<SchemataJobExecution>().AsNoTracking().Where(row => row.State == ExecutionState.Pending).ToListAsync();
        Assert.Equal(active.Count, pending.Count);
        var occurrence = Assert.Single(pending, row => row.Job == scheduled.CanonicalName);
        Assert.Equal(scheduled.ScheduleVersion, occurrence.ScheduleVersion);
        Assert.Equal(scheduled.NextRunTime, occurrence.StartTime);
        return scheduled;
    }

    private static async Task AssertOutputAsync(ReportScheduleLifecycleHost host, string name, string column) {
        await using var scope = host.Services.CreateAsyncScope();
        var reports = scope.ServiceProvider.GetRequiredService<IReportService>();
        var result = await reports.RunAsync(new() { Name = name });
        var row = Assert.Single(result.Response.Rows);
        Assert.Equal(column, Assert.Single(row.Keys));
        Assert.Equal(7, Convert.ToInt32(row[column]));
    }

    private static async Task ExecuteAndAssertSnapshotAsync(ReportScheduleLifecycleHost host, SchemataJob scheduled, string column) {
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<ScheduleDbContext>();
        var occurrence = await db.Set<SchemataJobExecution>().AsNoTracking().SingleAsync(
            row => row.Job == scheduled.CanonicalName && row.State == ExecutionState.Pending);
        await ExecuteAsync(services, scheduled, occurrence);
        await AssertSnapshotAsync(db, column);
    }

    private static async Task AssertSnapshotAsync(ScheduleDbContext db, string column) {
        var snapshot = await db.Set<SchemataReportSnapshot>().AsNoTracking().SingleAsync();
        Assert.Equal(ReportRunKind.Scheduled, snapshot.RunKind);
        Assert.Equal(SnapshotState.Succeeded, snapshot.State);
        var chunk = await db.Set<SchemataReportSnapshotChunk>().AsNoTracking().SingleAsync();
        using var json = JsonDocument.Parse(Assert.IsType<string>(chunk.Rows));
        var field = Assert.Single(Assert.Single(json.RootElement.EnumerateArray()).EnumerateObject());
        Assert.Equal(column, field.Name);
        Assert.Equal(7, field.Value.GetInt32());
    }

    private static Task ExecuteAsync(IServiceProvider services, SchemataJob scheduled, SchemataJobExecution occurrence) {
        var type = services.GetRequiredService<IScheduledJobRegistry>().Resolve(scheduled.JobKey!);
        Assert.NotNull(type);
        var generator = Assert.IsAssignableFrom<IScheduledJob>(ActivatorUtilities.CreateInstance(services, type));
        return generator.ExecuteAsync(new() {
            Job = scheduled.CanonicalName, JobKey = scheduled.JobKey, Subject = scheduled.Subject, Execution = occurrence,
            OccurrenceJob = scheduled, Variables = Assert.IsType<Dictionary<string, string?>>(scheduled.Variables),
        }, new AdviceContext(services), CancellationToken.None);
    }

    private sealed class Caller
    {
        public string? Identity { get; set; }
    }

    private sealed class CallerPropagator : IMessageContextPropagator
    {
        public const string Key = "application:report-caller";

        public void Capture(IDictionary<string, string?> items, IServiceProvider source) =>
            items[Key] = source.GetRequiredService<Caller>().Identity;

        public ValueTask RestoreAsync(IReadOnlyDictionary<string, string?> items, IServiceProvider target, CancellationToken ct = default) {
            target.GetRequiredService<Caller>().Identity = items.GetValueOrDefault(Key);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DefinitionBarrier : IReportDefinitionAdvisor
    {
        public PauseGate Gate { get; } = new();
        public int Order => 0;

        public async Task<AdviseResult> AdviseAsync(AdviceContext context, ReportDefinitionContext definition, CancellationToken ct) {
            await Gate.BlockAsync(ct);
            return AdviseResult.Continue;
        }
    }

    private sealed class DefinitionObserver(Action<ReportDefinitionContext> observe) : IReportDefinitionAdvisor
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext context, ReportDefinitionContext definition, CancellationToken ct) {
            observe(definition);
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class CountingProvider : IReportDefinitionProvider
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public ValueTask<QueryInsightRequest> GetDefinitionAsync(CancellationToken ct) {
            Interlocked.Increment(ref _calls);
            return ValueTask.FromResult(Query("program_value"));
        }
    }

    private sealed class TriggerBarrier : IJobLifecycleObserver
    {
        public PauseGate Gate { get; } = new();
        public TaskCompletionSource<ExecutionState> Outcome { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task OnScheduledAsync(SchemataJob job, CancellationToken ct) => Task.CompletedTask;
        public Task OnUnscheduledAsync(SchemataJob job, CancellationToken ct) => Task.CompletedTask;
        public Task OnTriggeredAsync(SchemataJob job, JobContext context, CancellationToken ct) => Gate.BlockAsync(ct);

        public Task OnSucceededAsync(SchemataJob job, JobContext context, CancellationToken ct) {
            Outcome.TrySetResult(ExecutionState.Succeeded);
            return Task.CompletedTask;
        }

        public Task OnFailedAsync(SchemataJob job, JobContext context, Exception exception, CancellationToken ct) {
            Outcome.TrySetException(exception);
            return Task.CompletedTask;
        }
    }

    private sealed class ReplacementStore : IReportDefinitionStore
    {
        private static ScheduleReport Replacement() {
            var report = Definition("configured", 3, "replacement_value");
            report.CanonicalName = "reports/configured";
            return report;
        }

        public ValueTask<(SchemataReport Report, QueryInsightRequest Query)?> ResolveAsync(string name, CancellationToken ct) =>
            ValueTask.FromResult<(SchemataReport, QueryInsightRequest)?>(name is "configured" or "reports/configured"
                ? (Replacement(), Query("replacement_value"))
                : null);

        public async IAsyncEnumerable<SchemataReport> ListPeriodicAsync([EnumeratorCancellation] CancellationToken ct) {
            ct.ThrowIfCancellationRequested();
            yield return Replacement();
            await Task.CompletedTask;
        }
    }

    private sealed class ProjectingStore(IDbContextFactory<ScheduleDbContext> contexts, bool includeUid = true) : IReportDefinitionStore
    {
        public async ValueTask<(SchemataReport Report, QueryInsightRequest Query)?> ResolveAsync(string name, CancellationToken ct) {
            await using var db = await contexts.CreateDbContextAsync(ct);
            var report = await db.Set<ScheduleReport>().AsNoTracking().FirstOrDefaultAsync(
                row => row.DeleteTime == null && (row.Name == name || row.CanonicalName == name), ct);
            if (report is null) return null;

            var publicSlot = report.IntervalTicks == TimeSpan.FromDays(2).Ticks;
            return (Project(report, publicSlot), Query(publicSlot ? "public_value" : "canonical_value"));
        }

        public async IAsyncEnumerable<SchemataReport> ListPeriodicAsync([EnumeratorCancellation] CancellationToken ct) {
            await using var db = await contexts.CreateDbContextAsync(ct);
            await foreach (var report in db.Set<ScheduleReport>().AsNoTracking()
                .Where(row => row.DeleteTime == null && row.Periodic).AsAsyncEnumerable().WithCancellation(ct)) {
                yield return Project(report, report.IntervalTicks == TimeSpan.FromDays(2).Ticks);
            }
        }

        private ScheduleReport Project(ScheduleReport report, bool publicSlot) {
            if (publicSlot) report.CanonicalName = null;
            if (!includeUid) report.Uid = default;
            report.Timestamp = default;
            return report;
        }
    }

    private sealed class StartupStoreBarrier(bool beforeEnumeration)
    {
        public bool BeforeEnumeration { get; } = beforeEnumeration;
        public PauseGate Gate { get; } = new();
    }

    private sealed class StartupStore(CompositeReportDefinitionStore store, StartupStoreBarrier? barrier = null) : IReportDefinitionStore
    {
        public ValueTask<(SchemataReport Report, QueryInsightRequest Query)?> ResolveAsync(string name, CancellationToken ct) =>
            store.ResolveAsync(name, ct);

        public async IAsyncEnumerable<SchemataReport> ListPeriodicAsync([EnumeratorCancellation] CancellationToken ct) {
            if (barrier is { BeforeEnumeration: true }) await barrier.Gate.BlockAsync(ct);
            await foreach (var report in store.ListPeriodicAsync(ct)) {
                yield return report;
            }
            if (barrier is { BeforeEnumeration: false }) await barrier.Gate.BlockAsync(ct);
        }
    }

    private sealed class UnscheduleBarrier(string? target = null, bool afterWrite = false) : IRequestPipelineAdvisor<UnscheduleJobRequest, Unit>
    {
        public string? Target { get; set; } = target;
        public PauseGate Gate { get; } = new();
        public int Order => 0;

        public async Task<Unit> AdviseAsync(AdviceContext ctx, UnscheduleJobRequest request,
            RequestHandlerContinuation<Unit> next, CancellationToken ct) {
            if (request.JobCanonicalName != Target) return await next(ct);

            if (!afterWrite) await Gate.BlockAsync(ct);
            var result = await next(ct);
            if (afterWrite) await Gate.BlockAsync(ct);
            return result;
        }
    }

    private sealed class ScheduleBarrier(string slot, int days, bool afterWrite = false)
        : IRequestPipelineAdvisor<ScheduleJobRequest<SchemataJob>, SchemataJob>
    {
        private readonly PauseGate _gate = new();
        public bool Enabled { get; set; }
        public TaskCompletionSource Captured => _gate.Captured;
        public TaskCompletionSource Release => _gate.Release;
        public int Order => 0;

        public async Task<SchemataJob> AdviseAsync(AdviceContext ctx, ScheduleJobRequest<SchemataJob> request,
            RequestHandlerContinuation<SchemataJob> next, CancellationToken ct) {
            if (!Enabled || request.Job.Key != slot || request.Job.IntervalTicks != TimeSpan.FromDays(days).Ticks) {
                return await next(ct);
            }

            if (!afterWrite) await _gate.BlockAsync(ct);
            var result = await next(ct);
            if (afterWrite) await _gate.BlockAsync(ct);
            return result;
        }
    }

    private sealed class PauseGate
    {
        private int _captured;
        public TaskCompletionSource Captured { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task BlockAsync(CancellationToken ct) {
            if (Interlocked.Exchange(ref _captured, 1) != 0) return;
            Captured.SetResult();
            await Release.Task.WaitAsync(ct);
        }
    }

    private sealed class CallbackBarrier(Operations delayed) : IResourceMutationCommittedAdvisor<ScheduleReport>
    {
        private int _captured;

        public TaskCompletionSource Captured { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Order => 0;

        public Func<CancellationToken, Task>? Prepare(ScheduleReport entity, Operations operation) =>
            operation == delayed ? BlockAsync : null;

        public async Task BlockAsync(CancellationToken ct) {
            if (Interlocked.Exchange(ref _captured, 1) == 0) {
                Captured.SetResult();
                await Release.Task.WaitAsync(ct);
            }
        }
    }
}
