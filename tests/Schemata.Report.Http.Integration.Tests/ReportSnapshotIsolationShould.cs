using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Common;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Report.Foundation.Queries;
using Schemata.Report.Foundation.Snapshots;
using Schemata.Report.Testing;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Enums;
using Schemata.Report.Skeleton.Models;
using Xunit;
using System.Threading;

namespace Schemata.Report.Http.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class ReportSnapshotIsolationShould
{
    [Theory]
    [InlineData(ReportDispatchMode.Default)]
    [InlineData(ReportDispatchMode.RabbitMqAfter)]
    public async Task Same_Leaf_Snapshots_Stay_Isolated_Across_Reports_Over_Http_And_Dispatch(ReportDispatchMode dispatchMode) {
        var factory = new WebAppFactory(dispatchMode);
        await factory.RunAsync(async unusedToken => {

            // Seed two distinct reports on the worker with the exact same leaf snapshot name ("daily").
            using (var seedScope = factory.ExecutionServices.CreateScope()) {
                var db = seedScope.ServiceProvider.GetRequiredService<TestDbContext>();
                foreach (var (report, values) in new[] { ("A", new[] { 10, 20 }), ("B", new[] { 110, 120 }) }) {
                    var snapName = $"reports/{report}/snapshots/daily";
                    db.ReportSnapshots.Add(new SchemataReportSnapshot {
                        Uid           = Guid.NewGuid(),
                        Name          = "daily",
                        CanonicalName = snapName,
                        Report        = report,
                        State         = SnapshotState.Succeeded,
                        RowCount      = values.Length,
                        ChunkCount    = 1,
                        CapturedAt    = DateTime.UtcNow,
                    });
                    db.ReportSnapshotChunks.Add(new SchemataReportSnapshotChunk {
                        Uid           = Guid.NewGuid(),
                        Name          = "page-0",
                        CanonicalName = $"{snapName}/chunks/page-0",
                        Report        = report,
                        Snapshot      = "daily",
                        Index         = 0,
                        RowCount      = values.Length,
                        Rows          = JsonSerializer.Serialize(values.Select(v => new Dictionary<string, object?> { ["value"] = v })),
                    });
                }

                await db.SaveChangesAsync();
            }

            using var client = factory.CreateClient();

            var pageA = await client.GetFromJsonAsync<JsonElement>("/v1/reports/A/snapshots/daily:read?page_size=5");
            Assert.Equal([10, 20], pageA.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("value").GetInt32()).ToArray());

            var pageB = await client.GetFromJsonAsync<JsonElement>("/v1/reports/B/snapshots/daily:read?page_size=5");
            Assert.Equal([110, 120], pageB.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("value").GetInt32()).ToArray());

            using var wrongReport = await client.GetAsync("/v1/reports/C/snapshots/daily:read?page_size=5");
            Assert.Equal(HttpStatusCode.NotFound, wrongReport.StatusCode);

            if (factory.IsRemote) {
                Assert.NotEmpty(factory.Broker!.Requests);
            }
        });
    }
}
