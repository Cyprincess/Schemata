using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Entity.Repository;
using Schemata.Report.Foundation.Definitions;
using Schemata.Report.Foundation.Jobs;
using Schemata.Report.Foundation.Runtime;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Enums;
using Schemata.Report.Testing;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Report.Foundation.Integration.Tests;

public partial class ReportScheduleLifecycleIntegrationShould
{
    [Fact]
    public async Task Startup_Source_Declares_Both_Dsl_And_Db_Periodic_Reports() {
        var records     = new List<SchemataReport> { PeriodicReport("database", "0 * * * *") };
        var persistence = new ReportPersistenceState();
        var services    = new ServiceCollection();
        var registry    = new Mock<IScheduledJobRegistry>();
        registry.Setup(value => value.ResolveKey(typeof(ReportGenerationJob<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>)))
            .Returns("app.report.schedule");
        services.AddSingleton(registry.Object);
        var reports     = new SchemataReportBuilder<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>(
            new(),
            services);
        reports.Define("dsl", definition => definition.Periodic(cron: "0 0 * * *"));
        services.AddScoped<IRepository<SchemataReport>>(_ => persistence.CreateRepository(records));
        AddDefinitionSource<ConfigurationReportDefinitionStore>(services);
        AddDefinitionSource<DatabaseReportDefinitionStore<SchemataReport>>(services);
        services.AddSingleton(new ReportRegistration(typeof(SchemataReport), typeof(SchemataReportSnapshot), typeof(SchemataReportSnapshotChunk)));
        services.AddSingleton<IReportDefinitionStore, CompositeReportDefinitionStore>();
        using var provider = services.BuildServiceProvider();
        var source = new ReportScheduleStartupSource<SchemataJob, SchemataJobExecution>(
            provider.GetRequiredService<IReportDefinitionStore>(), provider);

        var declarations = await ListAllAsync(source);

        Assert.Equal(2, declarations.Count);
        AssertDeclaration(Assert.Single(declarations, d => d.Job.Key == "report:dsl"), "dsl", "0 0 * * *");
        AssertDeclaration(Assert.Single(declarations, d => d.Job.Key == "report:database"), "database", "0 * * * *");
    }

    [Fact]
    public async Task Startup_Source_Skips_Db_Periodic_Row_Shadowed_By_Config_Definition() {
        var records     = new List<SchemataReport> { PeriodicReport("shadow", "0 0 * * *") };
        var persistence = new ReportPersistenceState();
        var services    = new ServiceCollection();
        var registry    = new Mock<IScheduledJobRegistry>();
        registry.Setup(value => value.ResolveKey(typeof(ReportGenerationJob<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>)))
            .Returns("app.report.schedule");
        services.AddSingleton(registry.Object);
        var reports     = new SchemataReportBuilder<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>(
            new(),
            services);
        reports.Define("shadow", definition => { });
        services.AddScoped<IRepository<SchemataReport>>(_ => persistence.CreateRepository(records));
        AddDefinitionSource<ConfigurationReportDefinitionStore>(services);
        AddDefinitionSource<DatabaseReportDefinitionStore<SchemataReport>>(services);
        services.AddSingleton(new ReportRegistration(typeof(SchemataReport), typeof(SchemataReportSnapshot), typeof(SchemataReportSnapshotChunk)));
        services.AddSingleton<IReportDefinitionStore, CompositeReportDefinitionStore>();
        using var provider = services.BuildServiceProvider();
        var source = new ReportScheduleStartupSource<SchemataJob, SchemataJobExecution>(
            provider.GetRequiredService<IReportDefinitionStore>(), provider);

        var declarations = await ListAllAsync(source);

        Assert.Empty(declarations);
    }

    private static async Task<List<ScheduleDeclaration<SchemataJob>>> ListAllAsync(
        IScheduleStartupSource<SchemataJob, SchemataJobExecution> source
    ) {
        var declarations = new List<ScheduleDeclaration<SchemataJob>>();
        await foreach (var declaration in source.ListAsync()) declarations.Add(declaration);
        return declarations;
    }

    private static SchemataReport PeriodicReport(string name, string expression) => new() {
        Name = name, Periodic = true, ScheduleKind = ReportScheduleKind.Cron, CronExpression = expression,
    };

    private static void AddDefinitionSource<TSource>(IServiceCollection services)
        where TSource : class {
        var source = typeof(TSource).GetInterface("Schemata.Report.Foundation.Definitions.IReportDefinitionSource")
                     ?? throw new InvalidOperationException("Report definition source contract is unavailable.");
        services.AddSingleton(source, typeof(TSource));
    }

    private static void AssertDeclaration(ScheduleDeclaration<SchemataJob> declaration, string name, string expression) {
        Assert.Equal($"report:{name}", declaration.Job.Key);
        Assert.Null(declaration.Job.Name);
        Assert.Null(declaration.Job.CanonicalName);
        Assert.Equal("app.report.schedule", declaration.Job.JobKey);
        Assert.Equal(ScheduleType.Cron, declaration.Job.ScheduleType);
        Assert.Equal(expression, declaration.Job.CronExpression);
        Assert.True(declaration.Variables.TryGetValue("report", out var target));
        Assert.Equal(name, target);
    }

}
