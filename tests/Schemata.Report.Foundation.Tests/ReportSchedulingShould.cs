using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Report.Foundation;
using Schemata.Report.Foundation.Advisors;
using Schemata.Report.Foundation.Commands;
using Schemata.Report.Foundation.Jobs;
using Schemata.Report.Foundation.Runtime;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Enums;
using Schemata.Report.Skeleton.Models;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Schemata.Report.Foundation.Tests;

public class ReportSchedulingShould
{
    private const string EffectiveKey = "app.report.schedule";

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData(null)]
    [InlineData("reports/canonical-daily")]
    public async Task Scheduled_Job_Uses_Report_Canonical_Subject(string? canonical) {
        var report = PeriodicReport("daily", "0 0 * * *");
        report.CanonicalName = canonical;
        using var services = CreateScheduleServices().BuildServiceProvider();
        var source = new ReportScheduleStartupSource<SchemataJob, SchemataJobExecution>(
            CreateDefinitionStore(report).Object, services);

        var declarations = await ListAllAsync(source);
        var declaration  = Assert.Single(declarations);

        Assert.Equal(report.CanonicalName, declaration.Job.Subject);
    }

    [Fact]
    public async Task Startup_Source_Declares_Periodic_Reports_Lazily_Without_Job_Repository() {
        var yielded = 0;
        var store   = new Mock<IReportDefinitionStore>(MockBehavior.Strict);
        store.Setup(value => value.ListPeriodicAsync(It.IsAny<CancellationToken>()))
             .Returns((CancellationToken _) => Enumerate());

        using var services = CreateScheduleServices().BuildServiceProvider();
        var source = new ReportScheduleStartupSource<SchemataJob, SchemataJobExecution>(store.Object, services);
        await using var enumerator = source.ListAsync(CancellationToken.None).GetAsyncEnumerator();
        Assert.Equal(0, yielded);
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(1, yielded);
        AssertDeclaration(enumerator.Current, "first", "0 0 * * *");
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(2, yielded);
        AssertDeclaration(enumerator.Current, "second", "0 6 * * *");
        Assert.False(await enumerator.MoveNextAsync());

        async IAsyncEnumerable<SchemataReport> Enumerate() {
            yielded++;
            yield return PeriodicReport("first", "0 0 * * *");
            await Task.Yield();
            yielded++;
            yield return PeriodicReport("second", "0 6 * * *");
        }
    }

    [Fact]
    public async Task Non_Periodic_Reports_Not_Declared() {
        using var services = CreateScheduleServices(key: null).BuildServiceProvider();
        var source = new ReportScheduleStartupSource<SchemataJob, SchemataJobExecution>(
            CreateDefinitionStore(new SchemataReport { Name = "manual", Periodic = false }).Object, services);

        var declarations = await ListAllAsync(source);

        Assert.Empty(declarations);
    }

    [Fact]
    public async Task A_Periodic_Declaration_With_No_Registered_Job_Fails_Before_Arming() {
        using var services = CreateScheduleServices(key: null).BuildServiceProvider();
        var source = new ReportScheduleStartupSource<SchemataJob, SchemataJobExecution>(
            CreateDefinitionStore(PeriodicReport("daily", "0 0 * * *")).Object, services);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ListAllAsync(source));

        Assert.Contains("is not registered", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task A_Mutation_Arms_The_Replacement_Store_Definition_At_A_Shared_Slot() {
        var scheduler = CreateScheduler();
        var winner = PeriodicReport("daily", "0 6 * * *");
        using var services = CreateSyncServices(scheduler.Object, StoredJob(), CreateDefinitionStore(winner).Object);
        var advisor = new AdviceReportScheduleSync<SchemataReport, SchemataJob, SchemataJobExecution>(services);

        var callback = advisor.Prepare(PeriodicReport("daily", "0 12 * * *"), Operations.Update);

        Assert.NotNull(callback);
        await callback(CancellationToken.None);

        VerifySchedule(scheduler, services, "daily", "0 6 * * *", Times.Once());
        scheduler.Verify(value => value.UnscheduleAsync(It.IsAny<string>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>(), It.IsAny<ScheduleRevision?>()), Times.Never);
    }

    [Fact]
    public async Task Definition_Removal_Unschedules() {
        var scheduler = CreateScheduler();
        scheduler.Setup(value => value.UnscheduleAsync("jobs/consumer-weekly", It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>(), It.IsAny<ScheduleRevision?>()))
                 .Returns(Task.CompletedTask);
        using var services = CreateSyncServices(scheduler.Object, StoredJob(), CreateDefinitionStore().Object);
        var advisor = new AdviceReportScheduleSync<SchemataReport, SchemataJob, SchemataJobExecution>(services);

        var callback = advisor.Prepare(PeriodicReport("daily", "0 0 * * *"), Operations.Delete);

        Assert.NotNull(callback);
        await callback(CancellationToken.None);

        scheduler.Verify(value => value.UnscheduleAsync(
            "jobs/consumer-weekly",
            It.Is<AdviceContext>(ctx => ReferenceEquals(ctx.ServiceProvider, services)),
            It.IsAny<CancellationToken>(), It.Is<ScheduleRevision?>(revision => revision.HasValue)), Times.Once);
        scheduler.Verify(
            value => value.ScheduleAsync(
                It.IsAny<SchemataJob>(),
                It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<AdviceContext>(),
                It.IsAny<CancellationToken>(), It.IsAny<ScheduleRevision?>()),
            Times.Never);
    }

    [Fact]
    public async Task Removing_A_Definition_Does_Not_Disarm_Another_Job_Using_Its_Slot() {
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>(MockBehavior.Strict);
        using var services = CreateSyncServices(scheduler.Object, StoredJobMock("previous.key").Object, CreateDefinitionStore().Object);
        var advisor = new AdviceReportScheduleSync<SchemataReport, SchemataJob, SchemataJobExecution>(services);
        var callback = advisor.Prepare(PeriodicReport("daily", "0 0 * * *"), Operations.Delete);

        Assert.NotNull(callback);
        await callback(CancellationToken.None);

        scheduler.Verify(value => value.UnscheduleAsync("jobs/consumer-weekly", It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>(), It.IsAny<ScheduleRevision?>()), Times.Never);
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public async Task Creation_Does_Not_Arm_A_Report_Omitted_By_The_Replacement_Store() {
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>(MockBehavior.Strict);
        using var services = CreateSyncServices(scheduler.Object, StoredJobMock("other.key").Object, CreateDefinitionStore().Object);
        var advisor = new AdviceReportScheduleSync<SchemataReport, SchemataJob, SchemataJobExecution>(services);

        var callback = advisor.Prepare(PeriodicReport("daily", "0 6 * * *"), Operations.Create);

        Assert.NotNull(callback);
        await callback(CancellationToken.None);

        scheduler.Verify(value => value.ScheduleAsync(
            It.IsAny<SchemataJob>(), It.IsAny<IReadOnlyDictionary<string, string?>>(), It.IsAny<AdviceContext>(),
            It.IsAny<CancellationToken>(), It.IsAny<ScheduleRevision?>()), Times.Never);
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public async Task Creating_A_Nonperiodic_Winner_Pauses_An_Existing_Schedule() {
        var winner = new SchemataReport { Name = "daily" };
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>(MockBehavior.Strict);
        scheduler.Setup(value => value.UnscheduleAsync("jobs/consumer-weekly", It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>(), It.IsAny<ScheduleRevision?>()))
                 .Returns(Task.CompletedTask);
        using var services = CreateSyncServices(scheduler.Object, StoredJob(), CreateDefinitionStore(winner).Object);
        var advisor = new AdviceReportScheduleSync<SchemataReport, SchemataJob, SchemataJobExecution>(services);

        var callback = advisor.Prepare(winner, Operations.Create);

        Assert.NotNull(callback);
        await callback(CancellationToken.None);
        scheduler.Verify(value => value.UnscheduleAsync("jobs/consumer-weekly", It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>(), It.IsAny<ScheduleRevision?>()), Times.Once);
    }

    [Trait("Layer", "Unit")]
    [Theory]
    [InlineData(Operations.Create)]
    [InlineData(Operations.Update)]
    [InlineData(Operations.Delete)]
    [InlineData(Operations.Undelete)]
    [InlineData(Operations.Expunge)]
    [InlineData(Operations.Purge)]
    public void Absent_Scheduler_Prepares_No_Callback_Without_Opening_Definitions_Or_Jobs(Operations operation) {
        var definitions = new Mock<IReportDefinitionStore>(MockBehavior.Strict);
        var jobs        = new Mock<IRepository<SchemataJob>>(MockBehavior.Strict);
        using var services = new ServiceCollection()
            .AddScoped<IReportDefinitionStore>(_ => throw new InvalidOperationException("Definition store must not be opened without scheduler."))
            .AddScoped<IRepository<SchemataJob>>(_ => throw new InvalidOperationException("Job repository must not be opened without scheduler."))
            .BuildServiceProvider();
        var advisor = new AdviceReportScheduleSync<SchemataReport, SchemataJob, SchemataJobExecution>(services);

        var callback = advisor.Prepare(PeriodicReport("daily", "0 6 * * *"), operation);

        Assert.Null(callback);
        definitions.VerifyNoOtherCalls();
        jobs.VerifyNoOtherCalls();
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public async Task Update_To_Non_Periodic_Disarms_Without_Rearm() {
        var scheduler = CreateScheduler();
        scheduler.Setup(value => value.UnscheduleAsync("jobs/consumer-weekly", It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>(), It.IsAny<ScheduleRevision?>()))
                 .Returns(Task.CompletedTask);
        using var services = CreateSyncServices(scheduler.Object, StoredJob(), CreateDefinitionStore().Object);
        var advisor = new AdviceReportScheduleSync<SchemataReport, SchemataJob, SchemataJobExecution>(services);

        var callback = advisor.Prepare(new SchemataReport { Name = "daily", Periodic = false }, Operations.Update);

        Assert.NotNull(callback);
        await callback(CancellationToken.None);

        scheduler.Verify(value => value.UnscheduleAsync("jobs/consumer-weekly", It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>(), It.IsAny<ScheduleRevision?>()), Times.Once);
        scheduler.Verify(
            value => value.ScheduleAsync(
                It.IsAny<SchemataJob>(),
                It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<AdviceContext>(),
                It.IsAny<CancellationToken>(), It.IsAny<ScheduleRevision?>()),
            Times.Never);
    }

    [Fact]
    public async Task Fire_Invokes_Generation_For_Named_Report() {
        var executor = new Mock<IRequestExecutor>(MockBehavior.Strict);
        executor.Setup(value => value.ExecuteAsync<RunReportRequest, ReportResult>(
                           It.Is<RunReportRequest>(request =>
                               request.Request.Name == "daily" && request.Request.Persist && request.Principal == null),
                           It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ReportResult());
        using var provider = new ServiceCollection().AddOptions().AddSingleton(executor.Object).BuildServiceProvider();
        var job = new ReportGenerationJob<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>(
            Options.Create(new SchemataReportOptions()));

        await job.ExecuteAsync(new() {
            Variables = new Dictionary<string, string?> { ["report"] = "daily" },
        }, new AdviceContext(provider), CancellationToken.None);

        executor.VerifyAll();
    }

    [Fact]
    public async Task Missing_CronExpression_Throws_Clear_Error() {
        using var services = CreateScheduleServices().BuildServiceProvider();
        var source = new ReportScheduleStartupSource<SchemataJob, SchemataJobExecution>(
            CreateDefinitionStore(new SchemataReport {
                Name         = "daily",
                Periodic     = true,
                ScheduleKind = ReportScheduleKind.Cron,
            }).Object, services);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ListAllAsync(source));

        Assert.Equal("Periodic report 'daily' requires a cron expression.", exception.Message);
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public async Task Prepared_Update_Resolves_The_Captured_Name_After_Entity_Mutation() {
        var scheduler = CreateScheduler();
        var selected = PeriodicReport("daily", "0 6 * * *");
        selected.CanonicalName = "reports/daily";
        using var services = CreateSyncServices(scheduler.Object, StoredJob(), CreateDefinitionStore(selected).Object);
        var advisor = new AdviceReportScheduleSync<SchemataReport, SchemataJob, SchemataJobExecution>(services);
        var report = PeriodicReport("daily", "0 6 * * *");
        report.CanonicalName = "reports/daily";

        var callback = advisor.Prepare(report, Operations.Update);
        report.CronExpression = "0 12 * * *";
        report.CanonicalName  = "reports/later";
        report.Name           = "later";

        Assert.NotNull(callback);
        await callback(CancellationToken.None);

        scheduler.Verify(value => value.ScheduleAsync(
            It.Is<SchemataJob>(job => job.Key == "report:reports/daily" && job.CronExpression == "0 6 * * *"),
            It.Is<IReadOnlyDictionary<string, string?>>(variables => variables["report"] == "reports/daily"),
            It.Is<AdviceContext>(ctx => ReferenceEquals(ctx.ServiceProvider, services)),
            It.IsAny<CancellationToken>(), It.IsAny<ScheduleRevision?>()), Times.Once);
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public async Task Startup_Source_Does_Not_Declare_Soft_Deleted_Periodic_Definitions() {
        using var services = CreateScheduleServices(key: null).BuildServiceProvider();
        var source = new ReportScheduleStartupSource<SchemataJob, SchemataJobExecution>(
            CreateDefinitionStore(new DeletedReport {
                Name = "deleted", Periodic = true, ScheduleKind = ReportScheduleKind.Cron,
                CronExpression = "0 0 * * *", DeleteTime = DateTime.UtcNow,
            }).Object, services);

        var declarations = await ListAllAsync(source);

        Assert.Empty(declarations);
    }

    [Trait("Layer", "Unit")]
    [Theory]
    [InlineData(Operations.Create, false)]
    [InlineData(Operations.Create, true)]
    [InlineData(Operations.Undelete, false)]
    [InlineData(Operations.Undelete, true)]
    public async Task Periodic_Winner_Is_Armed_Only_While_Active(Operations operation, bool deleted) {
        var scheduler = CreateScheduler();
        var winner = new DeletedReport {
            Name = "daily", Periodic = true, ScheduleKind = ReportScheduleKind.Cron, CronExpression = "0 6 * * *",
            DeleteTime = deleted ? DateTime.UnixEpoch : null,
        };
        using var services = CreateSyncServices(scheduler.Object, StoredJobMock("unrelated", present: false).Object,
            CreateDefinitionStore(winner).Object);
        var advisor = new AdviceReportScheduleSync<DeletedReport, SchemataJob, SchemataJobExecution>(services);

        var callback = advisor.Prepare(winner, operation);

        Assert.NotNull(callback);
        await callback(CancellationToken.None);
        VerifySchedule(scheduler, services, "daily", "0 6 * * *", deleted ? Times.Never() : Times.Once());
    }

    private sealed class DeletedReport : SchemataReport, ISoftDelete
    {
        public DateTime? DeleteTime { get; set; }

        public DateTime? PurgeTime { get; set; }
    }

    private static async Task<List<ScheduleDeclaration<SchemataJob>>> ListAllAsync(
        IScheduleStartupSource<SchemataJob, SchemataJobExecution> source
    ) {
        var result = new List<ScheduleDeclaration<SchemataJob>>();
        await foreach (var declaration in source.ListAsync(CancellationToken.None)) {
            result.Add(declaration);
        }

        return result;
    }

    private static ServiceProvider CreateSyncServices(
        IScheduler<SchemataJob, SchemataJobExecution> scheduler,
        IRepository<SchemataJob>                      jobs,
        IReportDefinitionStore                        definitions
    ) {
        return CreateScheduleServices()
            .AddSingleton(scheduler)
            .AddSingleton(jobs)
            .AddSingleton(definitions)
            .BuildServiceProvider();
    }

    private static IServiceCollection CreateScheduleServices(string? key = EffectiveKey) {
        var registry = new Mock<IScheduledJobRegistry>(MockBehavior.Strict);
        registry.Setup(value => value.ResolveKey(typeof(ReportGenerationJob<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>)))
            .Returns(key);
        return new ServiceCollection()
            .AddSingleton(new ReportRegistration(typeof(SchemataReport), typeof(SchemataReportSnapshot), typeof(SchemataReportSnapshotChunk)))
            .AddSingleton(registry.Object);
    }

    private static Mock<IScheduler<SchemataJob, SchemataJobExecution>> CreateScheduler() {
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>();
        scheduler.Setup(value => value.ScheduleAsync(
                     It.IsAny<SchemataJob>(),
                     It.IsAny<IReadOnlyDictionary<string, string?>>(),
                     It.IsAny<AdviceContext>(),
                     It.IsAny<CancellationToken>(), It.IsAny<ScheduleRevision?>()))
                 .Returns(Task.CompletedTask);
        return scheduler;
    }

    private static SchemataReport PeriodicReport(string name, string expression) {
        return new() {
            Name           = name,
            Periodic       = true,
            ScheduleKind   = ReportScheduleKind.Cron,
            CronExpression = expression,
        };
    }

    private static void AssertDeclaration(ScheduleDeclaration<SchemataJob> declaration, string name, string expression) {
        Assert.Equal($"report:{name}", declaration.Job.Key);
        Assert.Null(declaration.Job.Name);
        Assert.Null(declaration.Job.CanonicalName);
        Assert.Equal(EffectiveKey, declaration.Job.JobKey);
        Assert.Equal(ScheduleType.Cron, declaration.Job.ScheduleType);
        Assert.Equal(expression, declaration.Job.CronExpression);
        Assert.True(declaration.Variables.TryGetValue("report", out var target));
        Assert.Equal(name, target);
    }

    private static void VerifySchedule(
        Mock<IScheduler<SchemataJob, SchemataJobExecution>> scheduler,
        IServiceProvider                                    expectedServices,
        string                                              name,
        string                                              expression,
        Times                                               times
    ) {
        scheduler.Verify(
            value => value.ScheduleAsync(
                It.Is<SchemataJob>(job => job.Key == $"report:{name}"
                                          && job.Name == null && job.CanonicalName == null
                                          && job.JobKey == EffectiveKey
                                          && job.ScheduleType == ScheduleType.Cron
                                          && job.CronExpression == expression),
                It.Is<IReadOnlyDictionary<string, string?>>(variables => variables.ContainsKey("report")
                                                                    && variables["report"] == name),
                It.Is<AdviceContext>(ctx => ReferenceEquals(ctx.ServiceProvider, expectedServices)),
                It.IsAny<CancellationToken>(), It.IsAny<ScheduleRevision?>()),
            times);
    }

    private static IRepository<SchemataJob> StoredJob() => StoredJobMock().Object;

    private static Mock<IRepository<SchemataJob>> StoredJobMock(string jobKey = EffectiveKey, bool present = true) {
        var row = new SchemataJob {
            Key = "report:daily", JobKey = jobKey, Name = "consumer-weekly", CanonicalName = "jobs/consumer-weekly",
            State = JobState.Active, ScheduleType = ScheduleType.Cron, CronExpression = "0 0 * * *",
            Variables = new() { ["report"] = "daily" },
        };
        var mock = new Mock<IRepository<SchemataJob>>(MockBehavior.Strict);
        mock.Setup(r => r.FirstOrDefaultAsync(
                It.IsAny<Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>>>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<QueryOptions>()))
            .Returns((Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>> query, CancellationToken _, QueryOptions _) =>
                ValueTask.FromResult(query((present ? new[] { row } : []).AsQueryable()).FirstOrDefault()));
        return mock;
    }

    private static Mock<IReportDefinitionStore> CreateDefinitionStore(params SchemataReport[] reports) {
        var store = new Mock<IReportDefinitionStore>(MockBehavior.Strict);
        store.Setup(value => value.ResolveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .Returns((string name, CancellationToken _) => ValueTask.FromResult<(SchemataReport, QueryInsightRequest)?>(
                 reports.SingleOrDefault(report => report.Name == name) is { } report ? (report, new()) : null));
        store.Setup(value => value.ListPeriodicAsync(It.IsAny<CancellationToken>()))
             .Returns((CancellationToken ct) => PeriodicAsync(reports, ct));
        return store;
    }

    private static async IAsyncEnumerable<SchemataReport> PeriodicAsync(
        SchemataReport[] reports, [EnumeratorCancellation] CancellationToken ct
    ) {
        await Task.CompletedTask;
        foreach (var report in reports.Where(report => report.Periodic)) {
            ct.ThrowIfCancellationRequested();
            yield return report;
        }
    }
}
