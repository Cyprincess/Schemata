using System;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Report.Foundation;
using Schemata.Report.Skeleton.Entities;
using Xunit;

namespace Schemata.Report.Foundation.Tests;

public sealed class ReportDefinitionValidationShould
{
    [Fact]
    public void Duplicate_Define_Name_Throws() {
        var services = new ServiceCollection();
        var report = new SchemataReportBuilder<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>(new(), services);
        report.Define("sales", definition => definition.From("orders", alias: "o"));

        var duplicate = Assert.Throws<ArgumentException>(() => {
            report.Define("sales", definition => definition.From("orders", alias: "o"));
        });
        var empty = Assert.Throws<ArgumentException>(() => {
            report.Define(" ", definition => definition.From("orders", alias: "o"));
        });

        Assert.Contains("sales", duplicate.Message, StringComparison.Ordinal);
        Assert.Contains("name", empty.Message, StringComparison.OrdinalIgnoreCase);
    }
}
