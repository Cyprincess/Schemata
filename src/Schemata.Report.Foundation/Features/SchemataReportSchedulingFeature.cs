using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Entity.Repository.Advisors;
using Schemata.Report.Foundation.Advisors;
using Schemata.Report.Foundation.Runtime;
using Schemata.Report.Skeleton.Entities;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Report.Foundation.Features;

/// <summary>Registers periodic report scheduling and committed definition synchronization.</summary>
/// <typeparam name="TReport">Persisted report-definition entity type.</typeparam>
/// <typeparam name="TSnapshot">Persisted report-snapshot entity type.</typeparam>
/// <typeparam name="TChunk">Persisted report-snapshot chunk entity type.</typeparam>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <typeparam name="TExecution">The persisted execution entity type registered by the host.</typeparam>
[DependsOn(typeof(SchemataReportFeature<,,>))]
public sealed class SchemataReportSchedulingFeature<TReport, TSnapshot, TChunk, TJob, TExecution> : FeatureBase
    where TReport : SchemataReport, new()
    where TSnapshot : SchemataReportSnapshot, new()
    where TChunk : SchemataReportSnapshotChunk, new()
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    /// <summary>Default feature priority for Report scheduling.</summary>
    public const int DefaultPriority = SchemataReportFeature<TReport, TSnapshot, TChunk>.DefaultPriority + 300_000;

    public override int Priority => DefaultPriority;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        var selected = schemata.Get<ReportRegistration>(ReportRegistration.SelectionKey);
        if (selected?.Report != typeof(TReport)
         || selected.Snapshot != typeof(TSnapshot)
         || selected.Chunk != typeof(TChunk)) {
            return;
        }

        services.TryAddEnumerable(ServiceDescriptor.Scoped<
            IScheduleStartupSource<TJob, TExecution>,
            ReportScheduleStartupSource<TJob, TExecution>>());
        services.TryAddSingleton(new ReportSchedulingRegistration(typeof(TJob), typeof(IScheduler<TJob, TExecution>)) {
            ReadJob = ReportSchedule<TJob, TExecution>.ReadJobAsync,
        });
        services.TryAddEnumerable(ServiceDescriptor.Scoped<
            IResourceMutationCommittedAdvisor<TReport>,
            AdviceReportScheduleSync<TReport, TJob, TExecution>>());
    }
}
