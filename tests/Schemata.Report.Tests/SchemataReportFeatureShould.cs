using System;
using System.ComponentModel;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Report.Foundation;
using Xunit;
using Schemata.Report.Skeleton.Entities;

namespace Schemata.Report.Tests;

public class SchemataReportFeatureShould
{
    [Fact]
    public void Derived_Entity_Without_CanonicalName_Throws_At_Startup() {
        var builder = WebApplication.CreateBuilder();

        var exception = Assert.Throws<InvalidOperationException>(() => {
            builder.UseSchemata(schema => schema.UseReport<ReportWithoutCanonicalName, SchemataReportSnapshot, SchemataReportSnapshotChunk>());
        });

        Assert.Contains("CanonicalName", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Second_UseReport_With_Different_Types_Fails_Before_Invoking_Its_Options_Callback() {
        var builder = WebApplication.CreateBuilder();
        builder.UseSchemata(schema => {
            schema.UseReport(options => options.MaxInlineRows = 17);
            Assert.Throws<InvalidOperationException>(() =>
                schema.UseReport<AlternateReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>(
                    options => options.MaxInlineRows = 45));
        });

        using var provider = builder.Services.BuildServiceProvider();
        Assert.Equal(17, provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<SchemataReportOptions>>().Value.MaxInlineRows);
    }

    [Fact]
    public void UseReport_Depends_On_SchemataJsonSerializerFeature() {
        var builder = WebApplication.CreateBuilder();
        var hasSerializerFeature = false;

        builder.UseSchemata(schema => {
            schema.UseReport();
            hasSerializerFeature = schema.HasFeature<SchemataJsonSerializerFeature>();
        });

        Assert.True(hasSerializerFeature);
    }


    private sealed class ReportWithoutCanonicalName : SchemataReport;

    [CanonicalName("reports/{report}")]
    [DisplayName("Report")]
    private sealed class AlternateReport : SchemataReport;
}
