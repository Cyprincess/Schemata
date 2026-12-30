using System;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Report.Foundation;
using Schemata.Report.Testing;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Enums;
using Schemata.Report.Skeleton.Models;
using Xunit;

namespace Schemata.Report.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ReportSnapshotMutationShould
{
    [Theory]
    [InlineData("header", 0)]
    [InlineData("chunk", 1)]
    [InlineData("success", 3)]
    public async Task Vetoed_Mutations_Never_Publish_Success_And_Only_Committed_Rows_Are_Read(string veto, int committed) {
        using var factory = CreateFactory(new() { Veto = veto });
        await using var scope = factory.Services.CreateAsyncScope();
        var reports = scope.ServiceProvider.GetRequiredService<IReportService>();
        var request = new ReportRequest { Name = "dsl-records", Persist = true, Query = new() {
            Sources = [new() { Alias = "r", Name = "source-records" }],
            Transformations = [new() { OrderBy = "r.value" }],
            Selections = [new() { Field = "r.value" }],
        } };

        await Assert.ThrowsAsync<FailedPreconditionException>(() => reports.RunAsync(request).AsTask());

        var database = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        var headers = await database.ReportSnapshots.AsNoTracking().ToListAsync();
        var chunks = await database.ReportSnapshotChunks.AsNoTracking().OrderBy(chunk => chunk.Index).ToListAsync();
        Assert.Equal(Enumerable.Range(0, committed), chunks.Select(chunk => chunk.Index));
        Assert.Equal(committed, chunks.Sum(chunk => chunk.RowCount));
        if (veto == "header") {
            Assert.Empty(headers);
            return;
        }

        var header = Assert.Single(headers);
        Assert.Equal(SnapshotState.Failed, header.State);
        Assert.Equal(committed, header.RowCount);
        Assert.Equal(committed, header.ChunkCount);
        Assert.Null(header.CapturedAt);
        Assert.All(chunks, chunk => Assert.Equal(header.Name, chunk.Snapshot));
        using var client = factory.CreateClient();
        var page = await client.GetFromJsonAsync<JsonElement>($"/v1/{header.CanonicalName}:read?page_size={committed}");
        Assert.Equal(Enumerable.Range(1, committed), page.GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("value").GetInt32()));
        Assert.False(page.TryGetProperty("next_page_token", out _));
    }

    [Fact]
    public async Task Retention_Child_Veto_Rolls_Back_Previously_Staged_Deletes_And_Leaves_New_Snapshot_Succeeded() {
        var control = new MutationControl();
        using var factory = CreateFactory(control);
        await using var scope = factory.Services.CreateAsyncScope();
        var reports = scope.ServiceProvider.GetRequiredService<IReportService>();
        var request = new ReportRequest { Name = "retained-records", Persist = true };
        var first = await reports.RunAsync(request);
        var database = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        var victim = await database.ReportSnapshots.SingleAsync(header => header.CanonicalName == first.Snapshot);
        victim.CapturedAt = DateTime.UnixEpoch;
        await database.SaveChangesAsync();
        control.Veto = "retention";

        await Assert.ThrowsAsync<FailedPreconditionException>(() => reports.RunAsync(request).AsTask());

        var headers = await database.ReportSnapshots.AsNoTracking().OrderBy(header => header.CapturedAt).ToListAsync();
        Assert.Collection(headers, header => Assert.Equal(first.Snapshot, header.CanonicalName),
            header => Assert.NotEqual(first.Snapshot, header.CanonicalName));
        Assert.All(headers, header => {
            Assert.Equal(SnapshotState.Succeeded, header.State);
            Assert.Equal(3, header.RowCount);
            Assert.Equal(3, header.ChunkCount);
        });
        var chunks = await database.ReportSnapshotChunks.AsNoTracking().ToListAsync();
        Assert.Equal(6, chunks.Count);
        Assert.All(headers, header => Assert.Equal(new[] { 0, 1, 2 },
            chunks.Where(chunk => chunk.Snapshot == header.Name).OrderBy(chunk => chunk.Index).Select(chunk => chunk.Index)));
        using var client = factory.CreateClient();
        var page = await client.GetFromJsonAsync<JsonElement>($"/v1/{first.Snapshot}:read?page_size=3");
        Assert.Equal(new[] { 1, 2, 3 }, page.GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("value").GetInt32()).Order());
    }

    [Theory]
    [InlineData(ReportDispatchMode.Default, "header")]
    [InlineData(ReportDispatchMode.RabbitMqAfter, "header")]
    [InlineData(ReportDispatchMode.Default, "success")]
    [InlineData(ReportDispatchMode.RabbitMqAfter, "success")]
    public async Task Write_Veto_Never_Returns_Success_Across_Hosts(ReportDispatchMode dispatchMode, string veto) {
        var control = new MutationControl { Veto = veto };
        var factory = new WebAppFactory(
            dispatchMode,
            workerConfigure: services => {
                services.AddSingleton(control);
                services.AddScoped<IRepositoryAddAdvisor<SchemataReportSnapshot>, VetoHeader>();
                services.AddScoped<IRepositoryUpdateAdvisor<SchemataReportSnapshot>, VetoSuccess>();
                services.AddScoped<IRepositoryAddAdvisor<SchemataReportSnapshotChunk>, VetoChunk>();
                services.Configure<SchemataReportOptions>(options => options.ChunkSize = 1);
            });
        await factory.RunAsync(async unusedToken => {

            await using var scope = factory.Services.CreateAsyncScope();
            var reports = scope.ServiceProvider.GetRequiredService<IReportService>();
            var request = new ReportRequest {
                Name    = "dsl-records",
                Persist = true,
                Query   = new() {
                    Sources         = [new() { Alias = "r", Name = "source-records" }],
                    Transformations = [new() { OrderBy = "r.value" }],
                    Selections      = [new() { Field = "r.value" }],
                },
            };

            await Assert.ThrowsAsync<FailedPreconditionException>(() => reports.RunAsync(request).AsTask());

            using (var verifyScope = factory.ExecutionServices.CreateScope()) {
                var db = verifyScope.ServiceProvider.GetRequiredService<TestDbContext>();
                var headers = await db.ReportSnapshots.AsNoTracking().ToListAsync();
                if (veto == "header") {
                    Assert.Empty(headers);
                } else {
                    var header = Assert.Single(headers);
                    Assert.Equal(SnapshotState.Failed, header.State);
                    Assert.Null(header.CapturedAt);
                }
            }

            if (factory.IsRemote) {
                Assert.NotEmpty(factory.Broker!.Requests);
            }
        });
    }

    private static WebAppFactory CreateFactory(MutationControl control) => new(services => {
        services.AddSingleton(control);
        services.AddScoped<IRepositoryAddAdvisor<SchemataReportSnapshot>, VetoHeader>();
        services.AddScoped<IRepositoryUpdateAdvisor<SchemataReportSnapshot>, VetoSuccess>();
        services.AddScoped<IRepositoryAddAdvisor<SchemataReportSnapshotChunk>, VetoChunk>();
        services.AddScoped<IRepositoryRemoveAdvisor<SchemataReportSnapshotChunk>, VetoRetention>();
        services.Configure<SchemataReportOptions>(options => {
            options.ChunkSize = 1;
            options.Definitions.Add(new() { Name = "retained-records", Retention = new() { MaxCount = 1 }, Query = new() {
                Sources = [new() { Alias = "r", Name = "source-records" }],
                Selections = [new() { Field = "r.value" }],
            } });
        });
    });

    private sealed class MutationControl
    {
        public string? Veto { get; set; }
        public int Deletes { get; set; }
    }

    private sealed class VetoHeader(MutationControl control) : IRepositoryAddAdvisor<SchemataReportSnapshot>
    {
        public int Order => int.MaxValue;
        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataReportSnapshot> repository,
            SchemataReportSnapshot entity, MutationOptions options, CancellationToken ct) =>
            Task.FromResult(control.Veto == "header" ? AdviseResult.Block : AdviseResult.Continue);
    }

    private sealed class VetoSuccess(MutationControl control) : IRepositoryUpdateAdvisor<SchemataReportSnapshot>
    {
        public int Order => int.MaxValue;
        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataReportSnapshot> repository,
            SchemataReportSnapshot entity, MutationOptions options, CancellationToken ct) =>
            Task.FromResult(control.Veto == "success" && entity.State == SnapshotState.Succeeded ? AdviseResult.Block : AdviseResult.Continue);
    }

    private sealed class VetoChunk(MutationControl control) : IRepositoryAddAdvisor<SchemataReportSnapshotChunk>
    {
        public int Order => int.MaxValue;
        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataReportSnapshotChunk> repository,
            SchemataReportSnapshotChunk entity, MutationOptions options, CancellationToken ct) =>
            Task.FromResult(control.Veto == "chunk" && entity.Index == 1 ? AdviseResult.Block : AdviseResult.Continue);
    }

    private sealed class VetoRetention(MutationControl control) : IRepositoryRemoveAdvisor<SchemataReportSnapshotChunk>
    {
        public int Order => int.MaxValue;
        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataReportSnapshotChunk> repository,
            SchemataReportSnapshotChunk entity, MutationOptions options, CancellationToken ct) =>
            Task.FromResult(control.Veto == "retention" && ++control.Deletes == 2 ? AdviseResult.Block : AdviseResult.Continue);
    }
}
