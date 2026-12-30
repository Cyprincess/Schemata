using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Report.Foundation.Jobs;
using Schemata.Report.Testing;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Models;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Security.Skeleton;
using Xunit;

namespace Schemata.Report.Http.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class ReportSchedulingHttpShould
{
    [Fact]
    public async Task Report_Without_Transport_Mount_Remains_Local() {
        await using var factory = new WebAppFactory("WithoutReportTransports");
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var reports = scope.ServiceProvider.GetRequiredService<IReportService>();
        var result = await reports.RunAsync(new() { Name = "dsl-records" });
        Assert.Equal([1, 2, 3], result.Response.Rows.Select(row => Convert.ToInt32(row["value"])));
        using var definition = await client.GetAsync("/v1/reports");
        using var snapshots = await client.GetAsync("/v1/reports/dsl-records/snapshots");
        Assert.Equal(HttpStatusCode.NotFound, definition.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, snapshots.StatusCode);
    }

    [Fact]
    public async Task Generate_Without_Scheduling_Returns_A_Clear_Error_For_Sync_And_Async_Http() {
        using var factory = new WebAppFactory("WithoutScheduling");
        using var client  = factory.CreateClient();
        const string request = """
            { "query": { "sources": [{ "alias": "record", "name": "source-records" }] }, "persist": false
            """;

        var sync = await client.PostAsync(
                       "/v1/reports:generate",
                       new StringContent(request + ", \"sync\": true }", Encoding.UTF8, "application/json"));
        var asynchronous = await client.PostAsync(
                              "/v1/reports:generate",
                              new StringContent(request + " }", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.PreconditionFailed, sync.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, asynchronous.StatusCode);
        Assert.Contains("operation service", await sync.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("scheduler", await asynchronous.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }
}
