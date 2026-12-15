using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Core.Linking;
using Schemata.Entity.Repository;
using Schemata.Report.Foundation;
using Schemata.Report.Foundation.Linking;
using Schemata.Report.Foundation.Snapshots;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Tests.Fixtures;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Report.Tests;

public class ReportLinkContributorShould
{
    [Trait("Layer", "Unit")]
    [Fact]
    public void Periodic_Report_Emits_No_Schedule_Link_Without_Scheduling_Registration() {
        var builder = WebApplication.CreateBuilder();
        builder.UseSchemata(schema => schema.UseReport());

        using var app          = builder.Build();
        using var scope        = app.Services.CreateScope();
        var       contributors = scope.ServiceProvider.GetKeyedServices<ILinkContributor>(LinkTransports.Http);
        var       contributor  = Assert.Single(contributors.OfType<ReportLinkContributor>());
        var       report       = new SchemataReport { Name = "daily", CanonicalName = "reports/daily", Periodic = true };

        var links = contributor.GetLinks(new(new ResourceInstanceTarget(typeof(SchemataReport), "reports/daily"), report, null)).ToList();

        Assert.DoesNotContain(links, link => link.Title == "schedule");
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public void Periodic_Report_Emits_Schedule_Link_Targeting_Custom_Job_Type() {
        var builder = WebApplication.CreateBuilder();
        builder.UseSchemata(schema => schema
            .UseReport()
            .UseScheduling<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk, CustomJob, SchemataJobExecution>());

        using var app          = builder.Build();
        using var scope        = app.Services.CreateScope();
        var       contributors = scope.ServiceProvider.GetKeyedServices<ILinkContributor>(LinkTransports.Http);
        var       contributor  = Assert.Single(contributors.OfType<ReportLinkContributor>());
        var       report       = new SchemataReport { Name = "daily", CanonicalName = "reports/daily", Periodic = true };

        var links    = contributor.GetLinks(new(new ResourceInstanceTarget(typeof(SchemataReport), "reports/daily"), report, null)).ToList();
        var schedule = Assert.Single(links, link => link.Title == "schedule");
        var target   = Assert.IsType<ResourceCollectionTarget>(schedule.Target);

        Assert.Equal(LinkRelations.Related, schedule.Relation);
        Assert.Equal(typeof(CustomJob), target.Entity);
        Assert.Equal("key=\"report:reports/daily\"", target.Filter);
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public async Task Default_Snapshot_Store_Parses_Custom_Canonical_Name_Parent() {
        var persistence = new ReportPersistenceState();
        var snapshots   = new List<CustomSnapshot> {
            new() {
                Report        = "daily",
                Name          = "snap-1",
                CanonicalName = "analytics/daily/snapshots/snap-1",
            },
        };
        var chunks   = new List<SchemataReportSnapshotChunk>();
        var services = new ServiceCollection();
        services.AddScoped<IRepository<CustomSnapshot>>(_ => persistence.CreateRepository(snapshots));
        services.AddScoped<IRepository<SchemataReportSnapshotChunk>>(_ => persistence.CreateRepository(chunks));
        await using var provider = services.BuildServiceProvider();
        var             store    = new DefaultReportSnapshotStore<CustomReport, CustomSnapshot, SchemataReportSnapshotChunk>(
            provider.GetRequiredService<IServiceScopeFactory>());

        var resolved = await store.GetAsync("analytics/daily/snapshots/snap-1");
        var listed   = new List<SchemataReportSnapshot>();
        await foreach (var item in store.ListAsync("analytics/daily")) {
            listed.Add(item);
        }

        Assert.NotNull(resolved);
        Assert.Equal("analytics/daily/snapshots/snap-1", resolved.CanonicalName);
        Assert.Single(listed);
        await Assert.ThrowsAsync<InvalidArgumentException>(async () => await store.GetAsync("reports/daily/snapshots/snap-1"));
    }

    public sealed class CustomJob : SchemataJob;

    [CanonicalName("analytics/{analytic}")]
    public sealed class CustomReport : SchemataReport;

    [CanonicalName("analytics/{analytic}/snapshots/{snapshot}")]
    public sealed class CustomSnapshot : SchemataReportSnapshot;
}
