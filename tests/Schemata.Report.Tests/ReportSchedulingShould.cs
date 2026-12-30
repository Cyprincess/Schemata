using Schemata.Abstractions.Entities;
using Schemata.Report.Tests.Fixtures;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Schemata.Entity.Repository;
using Schemata.Dispatch;
using Schemata.Report.Foundation;
using Schemata.Report.Foundation.Commands;
using Schemata.Report.Foundation.Advisors;
using Schemata.Report.Skeleton;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

using Schemata.Report.Skeleton.Models;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Report.Foundation.Definitions;
using Schemata.Report.Foundation.Jobs;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Enums;

using Schemata.Abstractions.Advisors;
namespace Schemata.Report.Tests;

public class ReportSchedulingShould
{
    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData(null)]
    [InlineData("reports/canonical-daily")]
    public async Task Scheduled_Job_Uses_Report_Canonical_Subject(string? canonical) {
        var scheduler = CreateScheduler();
        var report = PeriodicReport("daily", "0 0 * * *");
        report.CanonicalName = canonical;
        SchemataJob? scheduled = null;
        scheduler.Setup(value => value.ScheduleAsync(It.IsAny<SchemataJob>(),
                It.IsAny<IReadOnlyDictionary<string, string?>>(), It.IsAny<CancellationToken>()))
            .Callback<SchemataJob, IReadOnlyDictionary<string, string?>, CancellationToken>((job, _, _) => scheduled = job)
            .Returns(Task.CompletedTask);
        var initializer = new ReportSchedulingInitializer<SchemataJob, SchemataJobExecution>(
            CreateDefinitionStore(report).Object, scheduler.Object);
        await initializer.StartAsync(CancellationToken.None);
        Assert.NotNull(scheduled);
        Assert.Equal(report.CanonicalName, scheduled.Subject);
    }

    [Fact]
    public async Task Initializer_Arms_Periodic_Reports() {
        var scheduler = CreateScheduler();
        var initializer = new ReportSchedulingInitializer<SchemataJob, SchemataJobExecution>(
            CreateDefinitionStore(PeriodicReport("daily", "0 0 * * *")).Object,
            scheduler.Object);

        await initializer.StartAsync(CancellationToken.None);

        VerifySchedule(scheduler, "daily", "0 0 * * *", Times.Once());
    }

    [Fact]
    public async Task Initializer_Arms_Both_Dsl_And_Db_Periodic_Reports() {
        var scheduler = CreateScheduler();
        var records = new List<SchemataReport> { PeriodicReport("database", "0 * * * *") };
        var persistence = new ReportPersistenceState();
        var services = new ServiceCollection();
        var reports = new SchemataReportBuilder<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>(
            new(),
            services);
        reports.Define("dsl", definition => definition.Periodic(cron: "0 0 * * *"));
        services.AddScoped<IRepository<SchemataReport>>(_ => persistence.CreateRepository(records));
        AddDefinitionSource<ConfigurationReportDefinitionStore>(services);
        AddDefinitionSource<DatabaseReportDefinitionStore<SchemataReport>>(services);
        services.AddSingleton(new ReportRegistration(typeof(SchemataReport), typeof(SchemataReportSnapshot), typeof(SchemataReportSnapshotChunk)));
        services.AddSingleton<IReportDefinitionStore, CompositeReportDefinitionStore>();
        using var provider = services.BuildServiceProvider();
        var initializer = new ReportSchedulingInitializer<SchemataJob, SchemataJobExecution>(
            provider.GetRequiredService<IReportDefinitionStore>(),
            scheduler.Object);

        await initializer.StartAsync(CancellationToken.None);

        VerifySchedule(scheduler, "dsl", "0 0 * * *", Times.Once());
        VerifySchedule(scheduler, "database", "0 * * * *", Times.Once());
    }

    [Fact]
    public async Task Initializer_Skips_Db_Periodic_Row_Shadowed_By_Config_Definition() {
        var scheduler = CreateScheduler();
        var records = new List<SchemataReport> { PeriodicReport("shadow", "0 0 * * *") };
        var persistence = new ReportPersistenceState();
        var services = new ServiceCollection();
        var reports = new SchemataReportBuilder<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>(
            new(),
            services);
        reports.Define("shadow", definition => { });
        services.AddScoped<IRepository<SchemataReport>>(_ => persistence.CreateRepository(records));
        AddDefinitionSource<ConfigurationReportDefinitionStore>(services);
        AddDefinitionSource<DatabaseReportDefinitionStore<SchemataReport>>(services);
        services.AddSingleton(new ReportRegistration(typeof(SchemataReport), typeof(SchemataReportSnapshot), typeof(SchemataReportSnapshotChunk)));
        services.AddSingleton<IReportDefinitionStore, CompositeReportDefinitionStore>();
        using var provider = services.BuildServiceProvider();
        var initializer = new ReportSchedulingInitializer<SchemataJob, SchemataJobExecution>(
            provider.GetRequiredService<IReportDefinitionStore>(),
            scheduler.Object);

        await initializer.StartAsync(CancellationToken.None);

        VerifySchedule(scheduler, "shadow", "0 0 * * *", Times.Never());
        scheduler.Verify(
            value => value.ScheduleAsync(
                It.IsAny<SchemataJob>(),
                It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Non_Periodic_Reports_Not_Armed() {
        var scheduler = CreateScheduler();
        var initializer = new ReportSchedulingInitializer<SchemataJob, SchemataJobExecution>(
            CreateDefinitionStore(new SchemataReport { Name = "manual", Periodic = false }).Object,
            scheduler.Object);

        await initializer.StartAsync(CancellationToken.None);

        scheduler.Verify(
            value => value.ScheduleAsync(
                It.IsAny<SchemataJob>(),
                It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Definition_Change_Reschedules() {
        var scheduler = CreateScheduler();
        scheduler.Setup(value => value.UnscheduleAsync("jobs/consumer-weekly", It.IsAny<CancellationToken>()))
                 .Returns(Task.CompletedTask);
        var advisor = new AdviceReportScheduleSync<SchemataReport, SchemataJob, SchemataJobExecution>(scheduler.Object, StoredJob());

        var callback = advisor.Prepare(PeriodicReport("daily", "0 6 * * *"), Operations.Update);

        Assert.NotNull(callback);
        await callback(CancellationToken.None);

        scheduler.Verify(value => value.UnscheduleAsync("jobs/consumer-weekly", It.IsAny<CancellationToken>()), Times.Once);
        VerifySchedule(scheduler, "daily", "0 6 * * *", Times.Once());
    }

    [Fact]
    public async Task Definition_Removal_Unschedules() {
        var scheduler = CreateScheduler();
        scheduler.Setup(value => value.UnscheduleAsync("jobs/consumer-weekly", It.IsAny<CancellationToken>()))
                 .Returns(Task.CompletedTask);
        var advisor = new AdviceReportScheduleSync<SchemataReport, SchemataJob, SchemataJobExecution>(scheduler.Object, StoredJob());

        var callback = advisor.Prepare(PeriodicReport("daily", "0 0 * * *"), Operations.Delete);

        Assert.NotNull(callback);
        await callback(CancellationToken.None);

        scheduler.Verify(value => value.UnscheduleAsync("jobs/consumer-weekly", It.IsAny<CancellationToken>()), Times.Once);
        scheduler.Verify(
            value => value.ScheduleAsync(
                It.IsAny<SchemataJob>(),
                It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public async Task Creation_Arms_Active_Periodic_Report() {
        var scheduler = CreateScheduler();
        var advisor = new AdviceReportScheduleSync<SchemataReport, SchemataJob, SchemataJobExecution>(scheduler.Object, StoredJob());

        var callback = advisor.Prepare(PeriodicReport("daily", "0 6 * * *"), Operations.Create);

        Assert.NotNull(callback);
        await callback(CancellationToken.None);

        VerifySchedule(scheduler, "daily", "0 6 * * *", Times.Once());
        scheduler.Verify(value => value.UnscheduleAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public void Creation_Of_Non_Periodic_Report_Prepares_No_Callback() {
        var advisor = new AdviceReportScheduleSync<SchemataReport, SchemataJob, SchemataJobExecution>(CreateScheduler().Object, StoredJob());

        var callback = advisor.Prepare(new SchemataReport { Name = "manual", Periodic = false }, Operations.Create);

        Assert.Null(callback);
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public async Task Update_To_Non_Periodic_Disarms_Without_Rearm() {
        var scheduler = CreateScheduler();
        scheduler.Setup(value => value.UnscheduleAsync("jobs/consumer-weekly", It.IsAny<CancellationToken>()))
                 .Returns(Task.CompletedTask);
        var advisor = new AdviceReportScheduleSync<SchemataReport, SchemataJob, SchemataJobExecution>(scheduler.Object, StoredJob());

        var callback = advisor.Prepare(new SchemataReport { Name = "daily", Periodic = false }, Operations.Update);

        Assert.NotNull(callback);
        await callback(CancellationToken.None);

        scheduler.Verify(value => value.UnscheduleAsync("jobs/consumer-weekly", It.IsAny<CancellationToken>()), Times.Once);
        scheduler.Verify(
            value => value.ScheduleAsync(
                It.IsAny<SchemataJob>(),
                It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Fire_Invokes_Generation_For_Named_Report() {
        var handler = new Mock<IRequestHandler<RunReportRequest, ReportResult>>(MockBehavior.Strict);
        handler.Setup(value => value.HandleAsync(
                          It.Is<RunReportRequest>(request =>
                              request.Request.Name == "daily"
                           && request.Request.Persist
                           && request.Principal == null),It.IsAny<AdviceContext>(), 
                          It.IsAny<CancellationToken>()))
               .ReturnsAsync(new ReportResult());
        using var provider = ReportTestHost.Create(
            ReportTestHost.CreateDriver(ReportTestRows.Create(1)),
            configure: services => {
                services.RemoveAll<IRequestHandler<RunReportRequest, ReportResult>>();
                services.RemoveAll<IReportService>();
                services.AddSingleton(new Mock<IReportService>(MockBehavior.Strict).Object);
                services.AddSingleton(handler.Object);
            });
        var job = new ReportGenerationJob<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>(
            provider.GetRequiredService<Schemata.Dispatch.IMessageExecutionScopeFactory>(),
            provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<SchemataReportOptions>>(),
            new(typeof(SchemataReport), typeof(SchemataReportSnapshot), typeof(SchemataReportSnapshotChunk)));

        await job.ExecuteAsync(new() {
            Variables = new Dictionary<string, string?> { ["report"] = "daily" },
        }, new global::Schemata.Abstractions.Advisors.AdviceContext(new global::Microsoft.Extensions.DependencyInjection.ServiceCollection().BuildServiceProvider()), CancellationToken.None);

        handler.VerifyAll();
    }

    [Fact]
    public async Task Missing_CronExpression_Throws_Clear_Error() {
        var scheduler = CreateScheduler();
        var initializer = new ReportSchedulingInitializer<SchemataJob, SchemataJobExecution>(
            CreateDefinitionStore(new SchemataReport {
                Name         = "daily",
                Periodic     = true,
                ScheduleKind = ReportScheduleKind.Cron,
            }).Object,
            scheduler.Object);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => initializer.StartAsync(CancellationToken.None));

        Assert.Equal("Periodic report 'daily' requires a cron expression.", exception.Message);
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public async Task Prepared_Update_Preserves_Configuration_Before_Later_Entity_Mutation() {
        var scheduler = CreateScheduler();
        var advisor = new AdviceReportScheduleSync<SchemataReport, SchemataJob, SchemataJobExecution>(scheduler.Object, StoredJob());
        var report = PeriodicReport("daily", "0 6 * * *");
        report.CanonicalName = "reports/daily";

        var callback = advisor.Prepare(report, Operations.Update);
        report.CronExpression = "0 12 * * *";
        report.CanonicalName = "reports/later";
        report.Name = "later";

        Assert.NotNull(callback);
        await callback(CancellationToken.None);

        scheduler.Verify(value => value.ScheduleAsync(
            It.Is<SchemataJob>(job => job.Key == "report:reports/daily" && job.CronExpression == "0 6 * * *"),
            It.Is<IReadOnlyDictionary<string, string?>>(variables => variables["report"] == "reports/daily"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public async Task Initializer_Does_Not_Arm_Soft_Deleted_Periodic_Definitions() {
        var scheduler = CreateScheduler();
        var initializer = new ReportSchedulingInitializer<SchemataJob, SchemataJobExecution>(
            CreateDefinitionStore(new DeletedReport {
                Name = "deleted", Periodic = true, ScheduleKind = ReportScheduleKind.Cron,
                CronExpression = "0 0 * * *", DeleteTime = DateTime.UtcNow,
            }).Object,
            scheduler.Object);

        await initializer.StartAsync(CancellationToken.None);

        scheduler.Verify(value => value.ScheduleAsync(It.IsAny<SchemataJob>(),
            It.IsAny<IReadOnlyDictionary<string, string?>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Trait("Layer", "Unit")]
    [Theory]
    [InlineData(Operations.Create)]
    [InlineData(Operations.Undelete)]
    public void Inactive_Periodic_Definition_Prepares_No_Arm_Callback(Operations operation) {
        var advisor = new AdviceReportScheduleSync<DeletedReport, SchemataJob, SchemataJobExecution>(CreateScheduler().Object, StoredJob());

        var callback = advisor.Prepare(new DeletedReport {
            Name = "daily", CanonicalName = "reports/daily", Periodic = true,
            ScheduleKind = ReportScheduleKind.Cron, CronExpression = "0 0 * * *",
            DeleteTime = DateTime.UtcNow,
        }, operation);

        Assert.Null(callback);
    }

    private sealed class DeletedReport : SchemataReport, ISoftDelete
    {
        public DateTime? DeleteTime { get; set; }

        public DateTime? PurgeTime { get; set; }
    }

    private static Mock<IScheduler<SchemataJob, SchemataJobExecution>> CreateScheduler() {
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>();
        scheduler.Setup(value => value.ScheduleAsync(
                     It.IsAny<SchemataJob>(),
                     It.IsAny<IReadOnlyDictionary<string, string?>>(),
                     It.IsAny<CancellationToken>()))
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

    private static void AddDefinitionSource<TSource>(IServiceCollection services)
        where TSource : class {
        var source = typeof(TSource).GetInterface("Schemata.Report.Foundation.Definitions.IReportDefinitionSource")
                     ?? throw new InvalidOperationException("Report definition source contract is unavailable.");
        services.AddSingleton(source, typeof(TSource));
    }

    private static void VerifySchedule(Mock<IScheduler<SchemataJob, SchemataJobExecution>> scheduler, string name, string expression, Times times) {
        scheduler.Verify(
            value => value.ScheduleAsync(
                It.Is<SchemataJob>(job => job.Key == $"report:{name}"
                                          && job.Name == null && job.CanonicalName == null
                                          && job.JobKey == ReportJobKeyResolver.Key
                                          && job.ScheduleType == ScheduleType.Cron
                                          && job.CronExpression == expression),
                It.Is<IReadOnlyDictionary<string, string?>>(variables => variables.ContainsKey("report")
                                                                    && variables["report"] == name),
                It.IsAny<CancellationToken>()),
            times);
    }

    private static IRepository<SchemataJob> StoredJob() {
        var rows = new List<SchemataJob> {
            new() { Key = "report:daily", Name = "consumer-weekly", CanonicalName = "jobs/consumer-weekly" },
        };
        return new ReportPersistenceState().CreateRepository(rows);
    }

    private static Mock<IReportDefinitionStore> CreateDefinitionStore(params SchemataReport[] reports) {
        var store = new Mock<IReportDefinitionStore>(MockBehavior.Strict);
        store.Setup(value => value.ResolveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .Returns(ValueTask.FromResult<(SchemataReport Report, QueryInsightRequest Query)?>(null));
        store.Setup(value => value.ListPeriodicAsync(It.IsAny<CancellationToken>()))
             .Returns((CancellationToken _) => ReportTestRows.ToAsync(reports.Where(report => report.Periodic)));
        return store;
    }
}
