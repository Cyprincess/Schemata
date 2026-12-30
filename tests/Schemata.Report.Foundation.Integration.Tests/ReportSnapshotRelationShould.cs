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

namespace Schemata.Report.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class ReportSnapshotRelationShould
{
    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Read_Daily_Snapshots_With_The_Same_Leaf_Only_From_Their_Owning_Report() {
        await using var fixture = new SnapshotRelationFixture();
        await fixture.CreateAsync();
        using var scope = fixture.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IReportSnapshotStore>();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        foreach (var (report, expected) in new[] { ("A", new[] { 1, 2, 3 }), ("B", new[] { 101, 102, 103 }) }) {
            var name = $"reports/{report}/snapshots/daily";
            var listed = new List<SchemataReportSnapshot>();
            await foreach (var snapshot in store.ListAsync($"reports/{report}")) listed.Add(snapshot);
            Assert.Equal(name, Assert.Single(listed).CanonicalName);
            var header = await store.GetAsync(name);
            Assert.NotNull(header);
            Assert.Equal(name, header.CanonicalName);
            Assert.Equal(report, header.Report);
            Assert.Equal("daily", header.Name);
            Assert.Equal(SnapshotState.Succeeded, header.State);
            Assert.Equal(3, header.RowCount);
            Assert.Equal(2, header.ChunkCount);
            var streamed = new List<int>();
            await foreach (var row in store.ReadRowsAsync(name)) streamed.Add(Value(row));
            Assert.Equal(expected, streamed);

            for (var index = 0; index < header.ChunkCount; index++) {
                var chunk = await store.GetChunkAsync(name, index);
                Assert.NotNull(chunk);
                Assert.Equal(report, chunk.Report);
                Assert.Equal("daily", chunk.Snapshot);
                Assert.Equal($"{name}/chunks/page-{index}", chunk.CanonicalName);
                Assert.Equal(expected.Skip(index * 2).Take(2),
                             JsonSerializer.Deserialize<JsonElement>(chunk.Rows!).EnumerateArray()
                                           .Select(row => row.GetProperty("value").GetInt32()));
            }
            Assert.Null(await store.GetChunkAsync(name, 2));

            var first = await dispatcher.SendAsync<ReadSnapshotRequest, ReadSnapshotResponse>(new() {
                CanonicalName = name, PageSize = 1,
            });
            Assert.Equal(expected.Take(1), first.Rows.Select(Value));
            Assert.NotNull(first.NextPageToken);
            var second = await dispatcher.SendAsync<ReadSnapshotRequest, ReadSnapshotResponse>(new() {
                CanonicalName = name, PageSize = 1, PageToken = first.NextPageToken,
            });
            Assert.Equal(expected.Skip(1).Take(1), second.Rows.Select(Value));
            Assert.NotNull(second.NextPageToken);
            var third = await dispatcher.SendAsync<ReadSnapshotRequest, ReadSnapshotResponse>(new() {
                CanonicalName = name, PageSize = 1, PageToken = second.NextPageToken,
            });
            Assert.Equal(expected.Skip(2), third.Rows.Select(Value));
            Assert.Null(third.NextPageToken);
        }
        Assert.Null(await store.GetAsync("reports/C/snapshots/daily"));
        Assert.Null(await store.GetChunkAsync("reports/C/snapshots/daily", 0));
        var missingRows = new List<IReadOnlyDictionary<string, object?>>();
        await foreach (var row in store.ReadRowsAsync("reports/C/snapshots/daily")) missingRows.Add(row);
        Assert.Empty(missingRows);
    }

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData("inline", "ad-hoc", new[] { 2, 3 })]
    [InlineData("ad-hoc", "inline", new[] { 1, 2, 3 })]
    public async Task Keep_Ad_Hoc_Snapshots_Within_Their_Explicit_Report_Owner(
        string removed, string surviving, int[] survivingValues
    ) {
        await using var fixture = new SnapshotRelationFixture();
        using var scope = fixture.Services.CreateScope();
        var services = scope.ServiceProvider;
        var mutation = services.GetRequiredService<IResourceMutation<SchemataReport>>();
        var reportQuery = new QueryInsightRequest {
            Sources = [new() { Alias = "record", Name = "source-records" }],
            Selections = [new() { Field = "value" }],
            Transformations = [new() { OrderBy = "value" }],
        };
        var definition = JsonSerializer.Serialize(reportQuery, SchemataJson.Default);
        await mutation.CreateAsync(new() { Name = "inline", Definition = definition });
        await mutation.CreateAsync(new() { Name = "ad-hoc", Definition = definition });
        reportQuery.Transformations = [
            new() { Filter = new() { Source = "record.value > 1", Language = "cel" } },
            new() { OrderBy = "value" },
        ];

        var reports = services.GetRequiredService<IReportService>();
        var named = await reports.RunAsync(new() { Name = "reports/inline", Persist = true });
        var adHoc = await reports.RunAsync(new() { Name = "reports/ad-hoc", Query = reportQuery, Persist = true });
        Assert.Equal("reports/inline/snapshots/daily", named.Snapshot);
        Assert.Equal("reports/ad-hoc/snapshots/daily", adHoc.Snapshot);

        var store = services.GetRequiredService<IReportSnapshotStore>();
        foreach (var (owner, values) in new[] { ("inline", new[] { 1, 2, 3 }), ("ad-hoc", new[] { 2, 3 }) }) {
            var snapshotName = $"reports/{owner}/snapshots/daily";
            var listed = new List<string?>();
            await foreach (var snapshot in store.ListAsync($"reports/{owner}")) listed.Add(snapshot.CanonicalName);
            Assert.Equal(snapshotName, Assert.Single(listed));
            Assert.Equal(snapshotName, (await store.GetAsync(snapshotName))?.CanonicalName);
            var chunk = Assert.IsType<SchemataReportSnapshotChunk>(await store.GetChunkAsync(snapshotName, 0));
            using var rows = JsonDocument.Parse(chunk.Rows!);
            Assert.Equal(values.Take(2), rows.RootElement.EnumerateArray()
                .Select(row => row.GetProperty("value").GetInt32()));
            Assert.Equal(values, await ReadValues(snapshotName));
        }

        var retainedReport = await fixture.RetainAsync(removed, new() { MaxCount = 0 });
        await services.GetRequiredService<ReportRetentionEnforcer<SchemataReportSnapshot, SchemataReportSnapshotChunk>>()
                      .EnforceAsync(retainedReport);

        var removedSnapshot = $"reports/{removed}/snapshots/daily";
        await foreach (var _ in store.ListAsync($"reports/{removed}")) {
            Assert.Fail("Retention must remove the selected report's snapshot.");
        }
        Assert.Null(await store.GetAsync(removedSnapshot));
        Assert.Null(await store.GetChunkAsync(removedSnapshot, 0));
        Assert.Null(await store.GetChunkAsync(removedSnapshot, 1));
        Assert.Equal(survivingValues, await ReadValues($"reports/{surviving}/snapshots/daily"));

        async Task<List<int>> ReadValues(string name) {
            var values = new List<int>();
            await foreach (var row in store.ReadRowsAsync(name)) values.Add(Value(row));
            return values;
        }
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Reject_Anonymous_Persistence_Without_Creating_Snapshots() {
        await using var fixture = new SnapshotRelationFixture();
        using var scope = fixture.Services.CreateScope();
        var services = scope.ServiceProvider;
        var reports = services.GetRequiredService<IReportService>();
        var request = new ReportRequest {
            Persist = true,
            Query = new() { Sources = [new() { Alias = "record", Name = "source-records" }] },
        };
        foreach (var error in new[] {
            await Assert.ThrowsAsync<InvalidArgumentException>(() => reports.RunAsync(request).AsTask()),
            await Assert.ThrowsAsync<InvalidArgumentException>(() => reports.GenerateAsync(request).AsTask()),
        }) {
            Assert.Equal(ReportResources.REPORT_SNAPSHOT_OWNER_REQUIRED,
                Assert.Single(error.Details!.OfType<ErrorInfoDetail>()).Reason);
        }

        var database = services.GetRequiredService<TestDbContext>();
        Assert.False(await database.ReportSnapshots.AnyAsync());
        Assert.False(await database.ReportSnapshotChunks.AnyAsync());
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Reject_Ad_Hoc_Persistence_For_A_Missing_Owner() {
        await using var fixture = new SnapshotRelationFixture();
        using var scope = fixture.Services.CreateScope();
        var reports = scope.ServiceProvider.GetRequiredService<IReportService>();
        var error = await Assert.ThrowsAsync<NotFoundException>(() => reports.RunAsync(new() {
            Name = "reports/missing",
            Persist = true,
            Query = new() { Sources = [new() { Alias = "record", Name = "source-records" }] },
        }).AsTask());

        Assert.Equal(ReportResources.REPORT_NOT_FOUND, Assert.Single(error.Details!.OfType<ErrorInfoDetail>()).Reason);
    }

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData("daily")]
    [InlineData("reports/A/snapshot/daily")]
    [InlineData("reports//snapshots/daily")]
    [InlineData("reports/A/snapshots/")]
    [InlineData("reports/A/snapshots/-")]
    [InlineData("reports/-/snapshots/daily")]
    public async Task Reject_Malformed_Snapshot_Targets_With_Structured_Argument_Errors(string name) {
        await using var fixture = new SnapshotRelationFixture();
        using var scope = fixture.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IReportSnapshotStore>();
        var header = await Assert.ThrowsAsync<InvalidArgumentException>(async () => await store.GetAsync(name));
        var chunk = await Assert.ThrowsAsync<InvalidArgumentException>(async () => await store.GetChunkAsync(name, 0));
        var rows = await Assert.ThrowsAsync<InvalidArgumentException>(async () => {
            await foreach (var row in store.ReadRowsAsync(name)) { Assert.Fail("Malformed targets cannot produce rows."); }
        });
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var page = await Assert.ThrowsAsync<InvalidArgumentException>(async () =>
            await dispatcher.SendAsync<ReadSnapshotRequest, ReadSnapshotResponse>(new() { CanonicalName = name }));
        foreach (var error in new[] { header, chunk, rows, page }) {
            Assert.Equal(SchemataResources.INVALID_NAME, Assert.Single(error.Details!.OfType<ErrorInfoDetail>()).Reason);
        }
    }

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData("A")]
    [InlineData("reports/")]
    [InlineData("reports/-")]
    [InlineData("reports/A/snapshots/daily")]
    public async Task Reject_Malformed_Report_List_Targets_With_Structured_Argument_Errors(string name) {
        await using var fixture = new SnapshotRelationFixture();
        using var scope = fixture.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IReportSnapshotStore>();
        var error = await Assert.ThrowsAsync<InvalidArgumentException>(async () => {
            await foreach (var snapshot in store.ListAsync(name)) { Assert.Fail("Malformed targets cannot produce headers."); }
        });
        Assert.Equal(SchemataResources.INVALID_NAME, Assert.Single(error.Details!.OfType<ErrorInfoDetail>()).Reason);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Retain_Only_The_Eligible_Parent_And_Preserve_Sibling_Daily_Chunks() {
        await using var fixture = new SnapshotRelationFixture();
        await fixture.CreateAsync();
        var report = await fixture.RetainAsync("A", new() { MaxCount = 0 });
        using (var scope = fixture.Services.CreateScope()) {
            await scope.ServiceProvider.GetRequiredService<ReportRetentionEnforcer<SchemataReportSnapshot, SchemataReportSnapshotChunk>>()
                       .EnforceAsync(report);
        }

        using var verification = fixture.Services.CreateScope();
        var database = verification.ServiceProvider.GetRequiredService<TestDbContext>();
        var header = Assert.Single(await database.ReportSnapshots.AsNoTracking().ToListAsync());
        Assert.Equal("reports/B/snapshots/daily", header.CanonicalName);
        var chunks = await database.ReportSnapshotChunks.AsNoTracking().OrderBy(row => row.Index).ToListAsync();
        Assert.Equal(new[] { "reports/B/snapshots/daily/chunks/page-0", "reports/B/snapshots/daily/chunks/page-1" },
                     chunks.Select(row => row.CanonicalName));
        var store = verification.ServiceProvider.GetRequiredService<IReportSnapshotStore>();
        Assert.Null(await store.GetAsync("reports/A/snapshots/daily"));
        Assert.Null(await store.GetChunkAsync("reports/A/snapshots/daily", 0));
        var rows = new List<int>();
        await foreach (var row in store.ReadRowsAsync(header.CanonicalName!)) rows.Add(Value(row));
        Assert.Equal(new[] { 101, 102, 103 }, rows);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Roll_Back_Chunk_Deletions_When_The_Victim_Header_Delete_Fails() {
        var failure = new InvalidOperationException("retention-header-failure");
        var advisor = new Mock<IRepositoryRemoveAdvisor<SchemataReportSnapshot>>();
        advisor.Setup(item => item.AdviseAsync(
                   It.IsAny<AdviceContext>(), It.IsAny<IRepository<SchemataReportSnapshot>>(),
                   It.IsAny<SchemataReportSnapshot>(), It.IsAny<MutationOptions>(), It.IsAny<CancellationToken>()))
               .ThrowsAsync(failure);
        await using var fixture = new SnapshotRelationFixture(services => services.AddScoped(_ => advisor.Object));
        await fixture.CreateAsync();
        var report = await fixture.RetainAsync("A", new() { MaxCount = 0 });
        using (var scope = fixture.Services.CreateScope()) {
            var observed = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await scope.ServiceProvider.GetRequiredService<ReportRetentionEnforcer<SchemataReportSnapshot, SchemataReportSnapshotChunk>>()
                           .EnforceAsync(report));
            Assert.Same(failure, observed);
        }

        using var verification = fixture.Services.CreateScope();
        var database = verification.ServiceProvider.GetRequiredService<TestDbContext>();
        Assert.Equal(new[] { "reports/A/snapshots/daily", "reports/B/snapshots/daily" },
                     (await database.ReportSnapshots.AsNoTracking().OrderBy(row => row.CanonicalName).ToListAsync())
                     .Select(row => row.CanonicalName));
        Assert.Equal(new[] {
            "reports/A/snapshots/daily/chunks/page-0", "reports/A/snapshots/daily/chunks/page-1",
            "reports/B/snapshots/daily/chunks/page-0", "reports/B/snapshots/daily/chunks/page-1",
        }, (await database.ReportSnapshotChunks.AsNoTracking().OrderBy(row => row.CanonicalName).ToListAsync())
           .Select(row => row.CanonicalName));
        var store = verification.ServiceProvider.GetRequiredService<IReportSnapshotStore>();
        foreach (var (parent, expected) in new[] { ("A", new[] { 1, 2, 3 }), ("B", new[] { 101, 102, 103 }) }) {
            var rows = new List<int>();
            await foreach (var row in store.ReadRowsAsync($"reports/{parent}/snapshots/daily")) rows.Add(Value(row));
            Assert.Equal(expected, rows);
        }
    }

    private static int Value(IReadOnlyDictionary<string, object?> row) => ((JsonElement)row["value"]!).GetInt32();

}
