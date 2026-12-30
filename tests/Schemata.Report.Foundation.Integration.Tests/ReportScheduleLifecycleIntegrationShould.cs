using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Entity.Repository;
using Schemata.Report.Foundation.Features;
using Schemata.Report.Foundation.Integration.Tests.Fixtures;
using Schemata.Report.Foundation.Jobs;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Enums;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;
using System.Threading;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Scheduling.Foundation.Commands;

namespace Schemata.Report.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
public partial class ReportScheduleLifecycleIntegrationShould
{
    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Rejected_Triple_Leaves_Previously_Installed_Scheduling_Operational() {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(configured: true, configureReport: schema => {
            Assert.Throws<InvalidOperationException>(() =>
                schema.Services.AddSchemataReport<ConflictingReport, ConflictingSnapshot, ConflictingChunk>(schema.Options));
            new SchemataReportSchedulingFeature<ConflictingReport, ConflictingSnapshot, ConflictingChunk, ConflictingJob, SchemataJobExecution>()
                .ConfigureServices(schema.Services, schema.Options, schema.Configurators, schema.Configuration, schema.Environment);
        });

        var configured = Assert.Single(await JobsAsync(host));
        Assert.Equal("report:configured", configured.Key);
        var report = NewReport("after-rejected-triple");
        Assert.Equal(MutationResult.Applied, await CreateAsync(host, report));
        var jobs = await JobsAsync(host);
        Assert.Equal(new[] { "report:configured", "report:reports/after-rejected-triple" },
            jobs.Where(job => job.State == JobState.Active).Select(job => job.Key).Order(StringComparer.Ordinal));
        var stored = Assert.Single(jobs, job => job.Key == "report:reports/after-rejected-triple");
        Assert.Equal("schemata.report.generate", stored.JobKey);
        Assert.Equal("reports/after-rejected-triple", stored.Variables!["report"]);
        var pending = await ExecutionsAsync(host);
        Assert.Equal(2, pending.Count(row => row.State == ExecutionState.Pending));
        Assert.Equal(stored.ScheduleVersion, Assert.Single(pending, row => row.Job == stored.CanonicalName).ScheduleVersion);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Same_Triple_Repetition_Arms_Each_Periodic_Report_Once() {
        var observer = new ScheduledObserver();
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(configured: true,
            configure: services => services.AddSingleton<IJobLifecycleObserver>(observer),
            configureReport: schema => schema.UseReport<ScheduleReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>().UseScheduling());

        var job = Assert.Single(await JobsAsync(host));
        Assert.Equal("report:configured", job.Key);
        Assert.Equal(job.Uid, Assert.Single(observer.Jobs).Uid);
        var execution = Assert.Single(await ExecutionsAsync(host));
        Assert.Equal(ExecutionState.Pending, execution.State);
        Assert.Equal(job.ScheduleVersion, execution.ScheduleVersion);
    }

    [CanonicalName("reports/{report}")]
    private sealed class ConflictingReport : SchemataReport;

    [CanonicalName("reports/{report}/snapshots/{snapshot}")]
    private sealed class ConflictingSnapshot : SchemataReportSnapshot;

    [CanonicalName("reports/{report}/snapshots/{snapshot}/chunks/{chunk}")]
    private sealed class ConflictingChunk : SchemataReportSnapshotChunk;

    private sealed class ConflictingJob : SchemataJob;

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Captured_Active_Recovery_Cannot_Overwrite_A_Committed_Pause() {
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var barrier = new RecoveryBarrier(captured, release);
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(configure: services =>
            services.AddSingleton<IRequestPipelineAdvisor<RescheduleJobRequest<SchemataJob>, Unit>>(barrier));
        var report = NewReport("recovery-race");
        await CreateAsync(host, report);
        var active = await AssertActiveAsync(host, report, report.IntervalTicks!.Value);
        barrier.Target = active.CanonicalName;
        var recovery = host.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>().RescheduleAsync(active, CancellationToken.None);
        try {
            await captured.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await host.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>().UnscheduleAsync(active.CanonicalName!, CancellationToken.None);
            var paused = await AssertPausedAsync(host, report);
            Assert.NotEqual(active.ScheduleVersion, paused.ScheduleVersion);
            release.SetResult();
            await recovery;
            var unchanged = await AssertPausedAsync(host, report);
            Assert.Equal(paused.ScheduleVersion, unchanged.ScheduleVersion);
            Assert.Equal(paused.Timestamp, unchanged.Timestamp);
        } finally {
            release.TrySetResult();
            await recovery;
        }
    }

    private sealed class RecoveryBarrier(TaskCompletionSource captured, TaskCompletionSource release)
        : IRequestPipelineAdvisor<RescheduleJobRequest<SchemataJob>, Unit>
    {
        public string? Target { get; set; }
        public int Order => 0;
        public async Task<Unit> AdviseAsync(AdviceContext context, RescheduleJobRequest<SchemataJob> request,
            RequestHandlerContinuation<Unit> next, CancellationToken ct) {
            if (Target is not null && request.Job.CanonicalName == Target) {
                captured.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            return await next(ct);
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Create_After_Host_Startup_Arms_One_Canonical_Slot_With_Consumer_Job_Name() {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync();
        Assert.IsType<DefaultScheduler<SchemataJob, SchemataJobExecution>>(host.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>());
        var report = NewReport("created");

        Assert.Equal(MutationResult.Applied, await CreateAsync(host, report));

        var job = await AssertActiveAsync(host, report, TimeSpan.FromDays(1).Ticks);
        Assert.StartsWith("consumer-", job.Name);
        Assert.Equal($"jobs/{job.Name}", job.CanonicalName);
        Assert.Equal(report.CanonicalName, job.Variables!["report"]);
        Assert.Equal(report.CanonicalName, (await ReportsAsync(host)).Single().CanonicalName);
    }

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData("app.report.generate")]
    [InlineData("SCHEMATA.REPORT.GENERATE")]
    public async Task Restart_Rekeys_The_Configured_Slot_And_Committed_Changes_Use_The_Same_Job_Key(string effectiveKey) {
        const string originalKey = "schemata.report.generate";
        var clock = new ReportClock(DateTimeOffset.UtcNow);
        var path = Path.Combine(Path.GetTempPath(), $"report-rekey-{Guid.NewGuid():n}.db");
        try {
            SchemataJob original;
            SchemataJobExecution prior;
            await using (var host = await ReportScheduleLifecycleHost.CreateAsync(configured: true, databasePath: path,
                configure: services => services.AddSingleton<TimeProvider>(clock))) {
                original = Assert.Single(await JobsAsync(host));
                Assert.Equal(originalKey, original.JobKey);
                prior = Assert.Single(await ExecutionsAsync(host), execution => execution.State == ExecutionState.Pending);
            }

            await using var restarted = await ReportScheduleLifecycleHost.CreateAsync(configured: true, databasePath: path,
                configure: services => services.AddSingleton<IScheduledJobRegistry>(sp => {
                    var registry = ActivatorUtilities.CreateInstance<DefaultScheduledJobRegistry>(sp);
                    registry.Register<ReportGenerationJob<ScheduleReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>(effectiveKey);
                    registry.Register<RetiredReportKeyJob>(originalKey);
                    return registry;
                }).AddSingleton<RetiredReportKeyJob>().AddSingleton<TimeProvider>(clock));

            var current = Assert.Single(await JobsAsync(restarted));
            Assert.Equal(original.Key, current.Key);
            Assert.Equal(original.CanonicalName, current.CanonicalName);
            Assert.Equal(effectiveKey, current.JobKey);
            Assert.NotEqual(original.ScheduleVersion, current.ScheduleVersion);
            var executions = await ExecutionsAsync(restarted);
            Assert.Equal(ExecutionState.Cancelled, Assert.Single(executions, row => row.Uid == prior.Uid).State);
            var occurrence = Assert.Single(executions, row => row.State == ExecutionState.Pending);
            Assert.Equal(effectiveKey, occurrence.JobKey);

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var scope = restarted.Services.CreateAsyncScope();
            var operation = await scope.ServiceProvider.GetRequiredService<IScheduler>()
                .TriggerAsync<ReportGenerationJob<ScheduleReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>(
                    new() { Variables = current.Variables! }, new AdviceContext(scope.ServiceProvider), deadline.Token);
            var result = await scope.ServiceProvider.GetRequiredService<IOperationService>()
                .WaitAsync(Assert.IsType<string>(operation.CanonicalName), deadline.Token);
            Assert.Null(result.Error);
            var db = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
            var header = await db.Set<SchemataReportSnapshot>().AsNoTracking().SingleAsync(deadline.Token);
            Assert.Equal("configured", header.Report);
            Assert.Equal(SnapshotState.Succeeded, header.State);

            var dispatcher = restarted.Services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
            await dispatcher.StopAsync(deadline.Token);
            clock.SetUtcNow(prior.StartTime > occurrence.StartTime ? prior.StartTime : occurrence.StartTime);
            await dispatcher.DispatchPendingAsync(deadline.Token);

            var dispatched = await ExecutionsAsync(restarted);
            var retired = Assert.Single(dispatched, row => row.Uid == prior.Uid);
            Assert.Equal(ExecutionState.Cancelled, retired.State);
            Assert.Equal(0, retired.Attempt);
            Assert.Equal(ExecutionState.Succeeded, Assert.Single(dispatched, row => row.Uid == occurrence.Uid).State);
            var periodic = await db.Set<SchemataReportSnapshot>().AsNoTracking().SingleAsync(row => row.Uid != header.Uid, deadline.Token);
            Assert.Equal("configured", periodic.Report);
            Assert.Equal(SnapshotState.Succeeded, periodic.State);
            Assert.Equal(0, restarted.Services.GetRequiredService<RetiredReportKeyJob>().Runs);

            var report = NewReport("stored");
            Assert.Equal(MutationResult.Applied, await CreateAsync(restarted, report));
            var stored = await AssertActiveAsync(restarted, report, report.IntervalTicks!.Value);
            Assert.Equal(effectiveKey, stored.JobKey);
            Assert.Equal(MutationResult.Applied, await DeleteAsync(restarted, report));
            await AssertPausedAsync(restarted, report);
        } finally {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Deleting_A_Report_Does_Not_Pause_A_Case_Distinct_Job_Using_Its_Slot() {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync();
        var report = NewReport("retired-key");
        Assert.Equal(MutationResult.Applied, await CreateAsync(host, report));
        var original = await AssertActiveAsync(host, report, report.IntervalTicks!.Value);
        var pending = Assert.Single(await ExecutionsAsync(host));

        var registry = host.Services.GetRequiredService<IScheduledJobRegistry>();
        registry.Register<ReportGenerationJob<ScheduleReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>("SCHEMATA.REPORT.GENERATE");
        registry.Register<RetiredReportKeyJob>("schemata.report.generate");

        Assert.Equal(MutationResult.Applied, await DeleteAsync(host, report));

        var kept = Assert.Single(await JobsAsync(host));
        Assert.Equal(JobState.Active, kept.State);
        Assert.Equal(original.ScheduleVersion, kept.ScheduleVersion);
        Assert.Equal(ExecutionState.Pending, Assert.Single(await ExecutionsAsync(host), row => row.Uid == pending.Uid).State);
    }

    private sealed class RetiredReportKeyJob : IScheduledJob
    {
        public int Runs { get; private set; }

        public Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
            Runs++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Period_Change_Replaces_Pending_Execution_And_Preserves_Job_Identity() {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync();
        var report = NewReport("changed");
        await CreateAsync(host, report);
        var before = await AssertActiveAsync(host, report, report.IntervalTicks!.Value);
        var original = (await ExecutionsAsync(host)).Single(execution => execution.State == ExecutionState.Pending);
        report.IntervalTicks = TimeSpan.FromDays(2).Ticks;

        Assert.Equal(MutationResult.Applied, await UpdateAsync(host, report));

        var after = await AssertActiveAsync(host, report, report.IntervalTicks.Value);
        Assert.Equal(before.Uid, after.Uid);
        Assert.Equal(before.CanonicalName, after.CanonicalName);
        Assert.NotEqual(before.ScheduleVersion, after.ScheduleVersion);
        Assert.Contains(await ExecutionsAsync(host), execution => execution.Uid == original.Uid && execution.State == ExecutionState.Cancelled);
        Assert.Equal(report.IntervalTicks, (await ReportsAsync(host)).Single().IntervalTicks);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Create_Nonperiodic_Definition_Leaves_No_Job() {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync();
        var report = NewReport("manual");
        report.Periodic = false;
        Assert.Equal(MutationResult.Applied, await CreateAsync(host, report));

        Assert.Empty(await JobsAsync(host));
        Assert.Empty(await ExecutionsAsync(host));
        Assert.False((await ReportsAsync(host)).Single().Periodic);
    }

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Undelete_Inactive_Or_Nonperiodic_Definition_Keeps_The_Job_Disarmed(bool periodic, bool deleted) {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync();
        var report = NewReport("inactive");
        await CreateAsync(host, report);
        await DeleteAsync(host, report);
        report.Periodic = periodic;
        report.DeleteTime = deleted ? report.DeleteTime : null;

        Assert.Equal(MutationResult.Applied, await UpdateAsync(host, report, Operations.Undelete));

        await AssertPausedAsync(host, report);
        Assert.Equal(deleted, (await ReportsAsync(host)).Single().DeleteTime.HasValue);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Update_To_Nonperiodic_Disarms_The_Existing_Slot() {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync();
        var report = NewReport("disabled");
        await CreateAsync(host, report);
        report.Periodic = false;

        Assert.Equal(MutationResult.Applied, await UpdateAsync(host, report));

        await AssertPausedAsync(host, report);
        Assert.False((await ReportsAsync(host)).Single().Periodic);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Soft_Delete_Disarms_And_Undelete_Rearms_The_Same_Job() {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync();
        var report = NewReport("restored");
        await CreateAsync(host, report);
        var original = await AssertActiveAsync(host, report, report.IntervalTicks!.Value);

        Assert.Equal(MutationResult.Applied, await DeleteAsync(host, report));
        Assert.NotNull((await ReportsAsync(host)).Single().DeleteTime);
        await AssertPausedAsync(host, report);

        report.DeleteTime = null;
        report.PurgeTime = null;
        Assert.Equal(MutationResult.Applied, await UpdateAsync(host, report, Operations.Undelete));

        var restored = await AssertActiveAsync(host, report, report.IntervalTicks.Value);
        Assert.Equal(original.Uid, restored.Uid);
        Assert.Null((await ReportsAsync(host)).Single().DeleteTime);
    }

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData(Operations.Expunge)]
    [InlineData(Operations.Purge)]
    public async Task Physical_Delete_Disarms_And_Removes_The_Definition(Operations operation) {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync();
        var report = NewReport("physical");
        await CreateAsync(host, report);

        Assert.Equal(MutationResult.Applied, await DeleteAsync(host, report, operation));

        Assert.Empty(await ReportsAsync(host));
        await AssertPausedAsync(host, report);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Bridge_Only_Host_Starts_And_Saves_Periodic_Report_Without_Scheduling_Runtime() {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync(installScheduler: false);
        Assert.Null(host.Services.GetService<IScheduler>());
        Assert.Null(host.Services.GetService<IScheduler<SchemataJob, SchemataJobExecution>>());

        var report = NewReport("bridge-only");
        Assert.Equal(MutationResult.Applied, await CreateAsync(host, report));
        report.IntervalTicks = TimeSpan.FromDays(2).Ticks;
        Assert.Equal(MutationResult.Applied, await UpdateAsync(host, report));
        Assert.Equal(MutationResult.Applied, await DeleteAsync(host, report));

        var saved = Assert.Single(await ReportsAsync(host));
        Assert.Equal("bridge-only", saved.Name);
        Assert.NotNull(saved.DeleteTime);
        Assert.Empty(await JobsAsync(host));
        Assert.Empty(await ExecutionsAsync(host));
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Shadowed_Database_Mutations_Keep_The_Selected_Configuration_Schedules() {
        var path = Path.Combine(Path.GetTempPath(), $"report-shadow-{Guid.NewGuid():n}.db");
        try {
            SchemataJob original;
            SchemataJobExecution originalPending;
            await using (var host = await ReportScheduleLifecycleHost.CreateAsync(configured: true, databasePath: path)) {
                original = Assert.Single(await JobsAsync(host));
                originalPending = Assert.Single(await ExecutionsAsync(host), e => e.State == ExecutionState.Pending);
                foreach (var shadow in new[] { NewReport("manual-configured"), NewReport("configured") }) {
                    Assert.Equal(MutationResult.Applied, await CreateAsync(host, shadow));
                    await AssertSelectedAsync(host, original);
                    shadow.IntervalTicks = TimeSpan.FromDays(2).Ticks;
                    Assert.Equal(MutationResult.Applied, await UpdateAsync(host, shadow));
                    await AssertSelectedAsync(host, original);
                    Assert.Equal(MutationResult.Applied, await DeleteAsync(host, shadow));
                    await AssertSelectedAsync(host, original);
                    shadow.DeleteTime = null;
                    shadow.PurgeTime = null;
                    Assert.Equal(MutationResult.Applied, await UpdateAsync(host, shadow, Operations.Undelete));
                    await AssertSelectedAsync(host, original);
                }
            }

            await using var restarted = await ReportScheduleLifecycleHost.CreateAsync(configured: true, databasePath: path);
            var job = await AssertSelectedAsync(restarted, original);
            Assert.Equal(original.NextRunTime, job.NextRunTime);
            var restartedPending = Assert.Single(await ExecutionsAsync(restarted), e => e.State == ExecutionState.Pending);
            Assert.Equal(originalPending.Uid, restartedPending.Uid);
            Assert.Equal(originalPending.StartTime, restartedPending.StartTime);
            var executor = ActivatorUtilities.CreateInstance<ReportGenerationJob<ScheduleReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>(restarted.Services);
            await using var execScope = restarted.Services.CreateAsyncScope();
            await executor.ExecuteAsync(new() { Variables = job.Variables! }, new AdviceContext(execScope.ServiceProvider), CancellationToken.None);

            await using var scope = restarted.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
            var header = await db.Set<SchemataReportSnapshot>().SingleAsync();
            Assert.Equal("configured", header.Report);
            Assert.Equal(ReportRunKind.Scheduled, header.RunKind);
            Assert.Equal(SnapshotState.Succeeded, header.State);
            var chunk = await db.Set<SchemataReportSnapshotChunk>().SingleAsync();
            using var rows = JsonDocument.Parse(chunk.Rows!);
            Assert.Equal(7, Assert.Single(rows.RootElement.EnumerateArray()).GetProperty("value").GetInt32());
        } finally {
            File.Delete(path);
        }

        static async Task<SchemataJob> AssertSelectedAsync(ReportScheduleLifecycleHost host, SchemataJob original) {
            var job = Assert.Single(await JobsAsync(host));
            Assert.Equal(original.Uid, job.Uid);
            Assert.Equal(original.ScheduleVersion, job.ScheduleVersion);
            Assert.Equal(JobState.Active, job.State);
            Assert.Equal(TimeSpan.FromDays(1).Ticks, job.IntervalTicks);
            Assert.Equal("report:configured", job.Key);
            var target = job.Variables!["report"];
            Assert.Equal("configured", target);
            var store = host.Services.GetRequiredService<IReportDefinitionStore>();
            var definition = await store.ResolveAsync(target!);
            Assert.NotNull(definition);
            Assert.Equal("configuration-source", Assert.Single(definition.Value.Query.Sources).Name);
            var manualDefinition = await store.ResolveAsync("manual-configured");
            Assert.NotNull(manualDefinition);
            Assert.False(manualDefinition.Value.Report.Periodic);
            Assert.Equal("configuration-source", Assert.Single(manualDefinition.Value.Query.Sources).Name);
            return job;
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Restart_Reconciles_Declared_And_Independent_Schedules_Once_Without_Replacing_Context() {
        var path = Path.Combine(Path.GetTempPath(), $"report-recovery-{Guid.NewGuid():n}.db");
        var observer = new ScheduledObserver();
        try {
            List<SchemataJob> original;
            List<SchemataJobExecution> originalOccurrences;
            await using (var host = await ReportScheduleLifecycleHost.CreateAsync(configured: true, configure: Configure, databasePath: path)) {
                var configured = Assert.Single(await JobsAsync(host));
                await using var scope = host.Services.CreateAsyncScope();
                var services = scope.ServiceProvider;
                var scheduler = services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
                var advice = new AdviceContext(services);
                services.GetRequiredService<StartupProbe>().Value = "report-owner";
                await scheduler.ScheduleAsync(configured, configured.Variables, advice, default);
                services.GetRequiredService<StartupProbe>().Value = "independent-owner";
                var independent = new SchemataJob {
                    Key = "app:independent", JobKey = "schemata.report.generate", State = JobState.Active,
                    ScheduleType = ScheduleType.OneTime, NextRunTime = DateTime.UtcNow.AddDays(2),
                };
                await scheduler.ScheduleAsync(independent, null, advice, default);
                original = await JobsAsync(host);
                originalOccurrences = (await ExecutionsAsync(host)).Where(e => e.State == ExecutionState.Pending).ToList();
            }

            observer.Jobs.Clear();
            await using var restarted = await ReportScheduleLifecycleHost.CreateAsync(configured: true, configure: Configure, databasePath: path);
            var jobs = await JobsAsync(restarted);
            Assert.Equal(2, jobs.Count);
            var pending = (await ExecutionsAsync(restarted)).Where(e => e.State == ExecutionState.Pending).ToList();
            Assert.Equal(2, pending.Count);
            Assert.Equal(2, observer.Jobs.Count);
            foreach (var (key, probe) in new[] { ("report:configured", "report-owner"), ("app:independent", "independent-owner") }) {
                var before = Assert.Single(original, job => job.Key == key);
                var after = Assert.Single(jobs, job => job.Key == key);
                Assert.Equal(JobState.Active, after.State);
                Assert.Equal(before.Uid, after.Uid);
                Assert.Equal(before.ScheduleVersion, after.ScheduleVersion);
                Assert.Equal(before.NextRunTime, after.NextRunTime);
                Assert.Equal(probe, after.MessageContext!["probe"]);
                var occurrence = Assert.Single(pending, row => row.Job == after.CanonicalName);
                Assert.Equal(Assert.Single(originalOccurrences, row => row.Job == before.CanonicalName).Uid, occurrence.Uid);
                Assert.Equal(probe, occurrence.MessageContext!["probe"]);
                Assert.Equal(after.Uid, Assert.Single(observer.Jobs, job => job.Key == key).Uid);
            }
        } finally {
            File.Delete(path);
        }

        void Configure(IServiceCollection services) => services.AddScoped<StartupProbe>()
            .AddScoped<IMessageContextPropagator, StartupProbe>()
            .AddSingleton<IJobLifecycleObserver>(observer);
    }

    private sealed class StartupProbe : IMessageContextPropagator
    {
        public string? Value { get; set; }

        public void Capture(IDictionary<string, string?> items, IServiceProvider source) =>
            items["probe"] = source.GetRequiredService<StartupProbe>().Value;

        public ValueTask RestoreAsync(IReadOnlyDictionary<string, string?> items, IServiceProvider target, CancellationToken ct = default) {
            target.GetRequiredService<StartupProbe>().Value = items.GetValueOrDefault("probe");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ScheduledObserver : IJobLifecycleObserver
    {
        public ConcurrentQueue<SchemataJob> Jobs { get; } = new();

        public Task OnScheduledAsync(SchemataJob job, CancellationToken ct) {
            Jobs.Enqueue(job);
            return Task.CompletedTask;
        }

        public Task OnUnscheduledAsync(SchemataJob job, CancellationToken ct) => Task.CompletedTask;
        public Task OnTriggeredAsync(SchemataJob job, JobContext context, CancellationToken ct) => Task.CompletedTask;
        public Task OnSucceededAsync(SchemataJob job, JobContext context, CancellationToken ct) => Task.CompletedTask;
        public Task OnFailedAsync(SchemataJob job, JobContext context, Exception exception, CancellationToken ct) => Task.CompletedTask;
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Outer_Create_Then_Update_Captures_Each_Projection_And_Last_Applied_Wins() {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync();
        var report = NewReport("outer-created");
        await using (var scope = host.Services.CreateAsyncScope()) {
            var transaction = scope.ServiceProvider.GetRequiredService<IUnitOfWork<ScheduleDbContext>>();
            var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<ScheduleReport>>();
            Assert.Equal(MutationResult.Applied, await mutation.CreateAsync(report, transaction));
            report.IntervalTicks = TimeSpan.FromDays(3).Ticks;
            Assert.Equal(MutationResult.Applied, await mutation.UpdateAsync(report, transaction));
            Assert.Empty(await JobsAsync(host));
            await transaction.CommitAsync();
        }

        var job = await AssertActiveAsync(host, report, TimeSpan.FromDays(3).Ticks);
        var executions = await ExecutionsAsync(host);
        var initial = Assert.Single(executions, execution => execution.State == ExecutionState.Cancelled);
        var final = Assert.Single(executions, execution => execution.State == ExecutionState.Pending);
        Assert.Equal(job.CanonicalName, initial.Job);
        Assert.True(final.StartTime - initial.StartTime >= TimeSpan.FromDays(1.5));
        Assert.Equal(TimeSpan.FromDays(3).Ticks, (await ReportsAsync(host)).Single().IntervalTicks);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Outer_Update_Then_Delete_Ends_With_No_Active_Schedule() {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync();
        var report = NewReport("outer-deleted");
        await CreateAsync(host, report);
        await using (var scope = host.Services.CreateAsyncScope()) {
            var transaction = scope.ServiceProvider.GetRequiredService<IUnitOfWork<ScheduleDbContext>>();
            var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<ScheduleReport>>();
            report.IntervalTicks = TimeSpan.FromDays(2).Ticks;
            Assert.Equal(MutationResult.Applied, await mutation.UpdateAsync(report, transaction));
            Assert.Equal(MutationResult.Applied, await mutation.DeleteAsync(report, transaction));
            Assert.Equal(TimeSpan.FromDays(1).Ticks, (await JobsAsync(host)).Single().IntervalTicks);
            await transaction.CommitAsync();
        }

        var job = await AssertPausedAsync(host, report);
        Assert.Equal(TimeSpan.FromDays(2).Ticks, job.IntervalTicks);
        Assert.NotNull((await ReportsAsync(host)).Single().DeleteTime);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Outer_Rollback_Leaves_Durable_Report_And_Job_State_Unchanged() {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync();
        var report = NewReport("rollback");
        await CreateAsync(host, report);
        var before = (await JobsAsync(host)).Single();
        var pending = (await ExecutionsAsync(host)).Single();
        await using (var scope = host.Services.CreateAsyncScope()) {
            var transaction = scope.ServiceProvider.GetRequiredService<IUnitOfWork<ScheduleDbContext>>();
            var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<ScheduleReport>>();
            report.IntervalTicks = TimeSpan.FromDays(4).Ticks;
            await mutation.UpdateAsync(report, transaction);
            await mutation.CreateAsync(NewReport("rolled-back-create"), transaction);
            await transaction.RollbackAsync();
        }

        var after = await AssertActiveAsync(host, report, TimeSpan.FromDays(1).Ticks);
        Assert.Equal(before.ScheduleVersion, after.ScheduleVersion);
        Assert.Equal(before.Timestamp, after.Timestamp);
        Assert.Equal(before.NextRunTime, after.NextRunTime);
        Assert.Equal(pending.Uid, (await ExecutionsAsync(host)).Single().Uid);
        Assert.Equal(TimeSpan.FromDays(1).Ticks, (await ReportsAsync(host)).Single().IntervalTicks);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Blocked_NoWrite_Create_Update_And_SoftDelete_Leave_Scheduling_Unchanged() {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync();
        host.Control.BlockCreate = true;
        Assert.Equal(MutationResult.NoWrite, await CreateAsync(host, NewReport("blocked")));
        Assert.Empty(await ReportsAsync(host));
        Assert.Empty(await JobsAsync(host));
        host.Control.BlockCreate = false;
        var report = NewReport("kept");
        await CreateAsync(host, report);
        var before = (await JobsAsync(host)).Single();
        var pending = (await ExecutionsAsync(host)).Single();
        host.Control.BlockUpdate = true;
        report.IntervalTicks = TimeSpan.FromDays(5).Ticks;

        Assert.Equal(MutationResult.NoWrite, await UpdateAsync(host, report));
        Assert.Equal(MutationResult.NoWrite, await DeleteAsync(host, report));

        var after = await AssertActiveAsync(host, report, TimeSpan.FromDays(1).Ticks);
        Assert.Equal(before.ScheduleVersion, after.ScheduleVersion);
        Assert.Equal(pending.Uid, (await ExecutionsAsync(host)).Single().Uid);
        var stored = (await ReportsAsync(host)).Single();
        Assert.Null(stored.DeleteTime);
        Assert.Equal(TimeSpan.FromDays(1).Ticks, stored.IntervalTicks);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Job_Write_Failures_Aggregate_While_Report_Commit_And_Later_Callback_Remain_Applied() {
        await using var host = await ReportScheduleLifecycleHost.CreateAsync();
        host.Control.RejectedPrefix = "report:reports/rejected";
        await using (var scope = host.Services.CreateAsyncScope()) {
            var transaction = scope.ServiceProvider.GetRequiredService<IUnitOfWork<ScheduleDbContext>>();
            var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<ScheduleReport>>();
            await mutation.CreateAsync(NewReport("rejected-one"), transaction);
            await mutation.CreateAsync(NewReport("rejected-two"), transaction);
            await mutation.CreateAsync(NewReport("accepted"), transaction);

            var failure = await Assert.ThrowsAsync<AggregateException>(() => transaction.CommitAsync());

            Assert.Equal(new[] {
                "Job write rejected: report:reports/rejected-one",
                "Job write rejected: report:reports/rejected-two",
            }, failure.InnerExceptions.Select(exception => exception.Message));
        }

        Assert.Equal(new[] { "accepted", "rejected-one", "rejected-two" },
            (await ReportsAsync(host)).Select(report => report.Name).OrderBy(name => name));
        var job = (await JobsAsync(host)).Single();
        Assert.Equal("report:reports/accepted", job.Key);
        Assert.Equal(JobState.Active, job.State);
        Assert.Equal(job.CanonicalName, (await ExecutionsAsync(host)).Single().Job);
    }

    private static ScheduleReport NewReport(string name) => new() {
        Name = name,
        Periodic = true,
        ScheduleKind = ReportScheduleKind.Periodic,
        IntervalTicks = TimeSpan.FromDays(1).Ticks,
    };

    private static async Task<MutationResult> CreateAsync(ReportScheduleLifecycleHost host, ScheduleReport report) {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IResourceMutation<ScheduleReport>>().CreateAsync(report);
    }

    private static async Task<MutationResult> UpdateAsync(ReportScheduleLifecycleHost host, ScheduleReport report, Operations operation = Operations.Update) {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IResourceMutation<ScheduleReport>>().UpdateAsync(report, operation: operation);
    }

    private static async Task<MutationResult> DeleteAsync(ReportScheduleLifecycleHost host, ScheduleReport report, Operations operation = Operations.Delete) {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IResourceMutation<ScheduleReport>>().DeleteAsync(report, operation: operation);
    }

    private static async Task<SchemataJob> AssertActiveAsync(ReportScheduleLifecycleHost host, ScheduleReport report, long interval) {
        var job = Assert.Single(await JobsAsync(host), job => job.Key == $"report:{report.CanonicalName}");
        Assert.Equal(JobState.Active, job.State);
        Assert.Equal(interval, job.IntervalTicks);
        var pending = Assert.Single(await ExecutionsAsync(host), execution => execution.Job == job.CanonicalName && execution.State == ExecutionState.Pending);
        Assert.Equal(job.ScheduleVersion, pending.ScheduleVersion);
        Assert.Equal(job.NextRunTime, pending.StartTime);
        return job;
    }

    private static async Task<SchemataJob> AssertPausedAsync(ReportScheduleLifecycleHost host, ScheduleReport report) {
        var job = Assert.Single(await JobsAsync(host), job => job.Key == $"report:{report.CanonicalName}");
        Assert.Equal(JobState.Paused, job.State);
        Assert.DoesNotContain(await ExecutionsAsync(host), execution => execution.Job == job.CanonicalName && execution.State == ExecutionState.Pending);
        return job;
    }

    private static async Task<List<SchemataJob>> JobsAsync(ReportScheduleLifecycleHost host) {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ScheduleDbContext>().Set<SchemataJob>().AsNoTracking().ToListAsync();
    }

    private static async Task<List<SchemataJobExecution>> ExecutionsAsync(ReportScheduleLifecycleHost host) {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ScheduleDbContext>().Set<SchemataJobExecution>().AsNoTracking().ToListAsync();
    }

    private static async Task<List<ScheduleReport>> ReportsAsync(ReportScheduleLifecycleHost host) {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ScheduleDbContext>().Set<ScheduleReport>().AsNoTracking().ToListAsync();
    }
}
