using Schemata.Report.Tests.Fixtures;
// PipelineHandler is a pipeline seam participant exercised through ResourceMethodOperationHandler.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Insight.Skeleton.Plan;
using Schemata.Messaging.Skeleton;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Messaging.Skeleton.Runtime;
using Schemata.Resource.Foundation.Handlers;
using Schemata.Report.Foundation;
using Schemata.Report.Skeleton;
using Schemata.Resource.Foundation;
using Schemata.Scheduling.Skeleton;
using Xunit;

using Schemata.Report.Skeleton.Models;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Report.Foundation.Commands;
using Schemata.Report.Foundation.Handlers;
using Schemata.Report.Foundation.Snapshots;
using Schemata.Report.Foundation.Jobs;
using Schemata.Report.Skeleton.Entities;

using Schemata.Abstractions.Advisors;
namespace Schemata.Report.Tests;

public class ReportMethodHandlerShould
{
    [Fact]
    public async Task Generate_Sync_Persisted_Uses_Operations_And_Host_Json_Without_Resolving_Scheduler() {
        var state      = new ReportPersistenceState();
        var driver     = ReportTestHost.CreateDriver(ReportTestRows.Create(1));
        var principal  = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity("test"));
        var operations = new Mock<IOperationService>();
        string? output = null;
        operations.Setup(service => service.ExecuteAsync(
                      "generate", It.IsAny<Func<Operation, CancellationToken, ValueTask<string?>>>(), It.IsAny<CancellationToken>()))
                  .Returns(async (string method, Func<Operation, CancellationToken, ValueTask<string?>> execute, CancellationToken ct) => {
                      output = await execute(new() { Name = "consumer-inline", CanonicalName = "operations/consumer-inline" }, ct);
                      return new() { Done = true };
                  });

        using var provider = ReportTestHost.Create(
            driver,
            state,
            configure: services => {
                services.AddSingleton(operations.Object);
                services.AddScoped<IScheduler>(_ => throw new InvalidOperationException("Synchronous generation resolved the scheduler."));
                services.Configure<JsonSerializerOptions>(json =>
                    json.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseUpper);
            });
        using var scope = provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<GenerateHandler<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>();
        var request = GenerateRequest(persist: true, sync: true);
        request.Principal = principal;

        await handler.HandleAsync(request, Advice(), default);

        var snapshot = Assert.Single(state.Snapshots);
        Assert.Equal("operations/consumer-inline", snapshot.Operation);
        Assert.NotNull(output);
        using var terminal = JsonDocument.Parse(output);
        Assert.Equal(snapshot.CanonicalName, terminal.RootElement.GetProperty("SNAPSHOT").GetString());
        operations.Verify(service => service.ExecuteAsync(
            "generate", It.IsAny<Func<Operation, CancellationToken, ValueTask<string?>>>(), It.IsAny<CancellationToken>()), Times.Once);
        driver.Verify(value => value.ExecuteAsync(
                          It.IsAny<SubPlan>(),
                          It.IsAny<QueryInsightRequest>(),
                          principal,
                          It.IsAny<CancellationToken>()),
                      Times.Once);
    }

    [Fact]
    public async Task Generate_Async_Returns_Pending_Operation() {
        JobContext? context = null;
        var scheduler  = ReportTestHost.CreateScheduler((triggerContext, _) => context = triggerContext);
        var operations = new Mock<IOperationService>(MockBehavior.Strict);
        using var provider = ReportTestHost.Create(
            ReportTestHost.CreateDriver(ReportTestRows.Create(1)),
            configure: services => {
                ReportTestHost.RegisterScheduler(services, scheduler);
                services.AddSingleton(operations.Object);
                services.AddScoped<GenerateHandler<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>();
            });
        using var scope = provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<GenerateHandler<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>();

        var request = GenerateRequest(persist: true);
        var result = await handler.HandleAsync(request, Advice(), default);

        Assert.False(result.Done);
        Assert.NotNull(context);
        Assert.Equal("generate", context!.Method);
        Assert.NotNull(context.ArgsJson);
        var replayed = Assert.IsType<ReportRequest>(
            JsonSerializer.Deserialize<ReportRequest>(context.ArgsJson!, SchemataJson.Default));
        Assert.True(replayed.Persist);
        Assert.Equal(ReportTestHost.TestReportName, replayed.Name);
        Assert.NotNull(replayed.Query);
        var source = Assert.Single(replayed.Query!.Sources);
        Assert.Equal(("r", "rows"), (source.Alias, source.Name));
        scheduler.Verify(
            value => value.TriggerAsync<ReportGenerationJob<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>(
                It.IsAny<JobContext>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
        operations.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Read_Pages_Through_Chunks_Statelessly() {
        var snapshot = new SchemataReportSnapshot {
            CanonicalName = "reports/daily/snapshots/current",
            ChunkCount    = 3,
        };
        var loadedChunkIndexes = new List<int>();
        var store = CreateSnapshotStore(snapshot, [Chunk(0), Chunk(1), Chunk(2)], loadedChunkIndexes);
        var options = Options.Create(new SchemataReportOptions { MaxReadPageSize = 2_000 });
        var handler = new ReadSnapshotHandler<SchemataReportSnapshot>(store.Object, options, new EphemeralDataProtectionProvider());

        var first = await handler.HandleAsync(
            new() { CanonicalName = snapshot.CanonicalName, PageSize = 1_500 },
            Advice(),
            default);
        var second = await handler.HandleAsync(
            new() {
                CanonicalName = snapshot.CanonicalName,
                PageSize      = 1_500,
                PageToken     = first.NextPageToken,
            },
            Advice(),
            default);

        Assert.Equal(1_500, first.Rows.Count);
        Assert.NotNull(first.NextPageToken);
        Assert.Equal(1_500, second.Rows.Count);
        Assert.Null(second.NextPageToken);
        Assert.Equal([0, 1, 1, 2], loadedChunkIndexes);
    }

    [Trait("Layer", "Component")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_Rejects_A_Disappeared_Or_Reconstructed_Snapshot_Before_Returning_Rows(bool reconstructed) {
        var name = "reports/daily/snapshots/current";
        var original = new SchemataReportSnapshot { Uid = Guid.NewGuid(), CanonicalName = name, ChunkCount = 1 };
        var store = new Mock<IReportSnapshotStore>(MockBehavior.Strict);
        store.SetupSequence(value => value.GetAsync(name, It.IsAny<CancellationToken>()))
            .ReturnsAsync(original)
            .ReturnsAsync(reconstructed ? new SchemataReportSnapshot { Uid = Guid.NewGuid(), CanonicalName = name, ChunkCount = 1 } : null);
        store.Setup(value => value.GetChunkAsync(name, 0, It.IsAny<CancellationToken>())).ReturnsAsync(Chunk(0));
        var handler = new ReadSnapshotHandler<SchemataReportSnapshot>(store.Object,
            Options.Create(new SchemataReportOptions()), new EphemeralDataProtectionProvider());
        var error = await Assert.ThrowsAsync<InvalidArgumentException>(() => handler.HandleAsync(new() { CanonicalName = name, PageSize = 1 }, Advice()));
        Assert.Equal(ReportResources.REPORT_SNAPSHOT_NOT_FOUND,
            Assert.Single(error.Details!.OfType<Schemata.Abstractions.Errors.ErrorInfoDetail>()).Reason);
    }

    [Fact]
    public async Task Read_Missing_Snapshot_Throws_NotFound() {
        const string name = "reports/daily/snapshots/missing";
        var store = new Mock<IReportSnapshotStore>(MockBehavior.Strict);
        store.Setup(value => value.GetAsync(name, It.IsAny<CancellationToken>())).ReturnsAsync((SchemataReportSnapshot?)null);
        var handler = new ReadSnapshotHandler<SchemataReportSnapshot>(store.Object,
            Options.Create(new SchemataReportOptions()), new EphemeralDataProtectionProvider());

        var error = await Assert.ThrowsAsync<NotFoundException>(() => handler.HandleAsync(new() { CanonicalName = name }, Advice()));

        Assert.Equal(404, error.Code);
        Assert.Equal(ReportResources.REPORT_SNAPSHOT_NOT_FOUND,
            Assert.Single(error.Details!.OfType<Schemata.Abstractions.Errors.ErrorInfoDetail>()).Reason);
    }

    [Fact]
    public async Task Read_Invalid_Token_Throws_InvalidArgument() {
        var snapshot = new SchemataReportSnapshot { CanonicalName = "reports/daily/snapshots/current" };
        var options  = Options.Create(new SchemataReportOptions());
        var handler = new ReadSnapshotHandler<SchemataReportSnapshot>(
            CreateSnapshotStore(snapshot, [], []).Object,
            options, new EphemeralDataProtectionProvider());

        var error = await Assert.ThrowsAsync<InvalidArgumentException>(async () => {
            await handler.HandleAsync(
                new() {
                    CanonicalName = snapshot.CanonicalName,
                    PageToken     = "not-a-report-token",
                },
                Advice(),
                default);
        });

        Assert.Equal(Schemata.Abstractions.SchemataResources.INVALID_PAGE_TOKEN,
            Assert.Single(error.Details!.OfType<Schemata.Abstractions.Errors.ErrorInfoDetail>()).Reason);
    }

    [Fact]
    public async Task Read_Clamps_Page_Size_Above_Max() {
        var snapshot = new SchemataReportSnapshot {
            CanonicalName = "reports/daily/snapshots/current",
            ChunkCount    = 3,
        };
        var loadedChunkIndexes = new List<int>();
        var store = CreateSnapshotStore(snapshot, [Chunk(0), Chunk(1), Chunk(2)], loadedChunkIndexes);
        var options = Options.Create(new SchemataReportOptions { MaxReadPageSize = 1_000 });
        var handler = new ReadSnapshotHandler<SchemataReportSnapshot>(store.Object, options, new EphemeralDataProtectionProvider());

        var page = await handler.HandleAsync(
            new() {
                CanonicalName = snapshot.CanonicalName,
                PageSize      = 5_000,
            },
            Advice(),
            default);

        Assert.Equal(1_000, page.Rows.Count);
        Assert.NotNull(page.NextPageToken);
        Assert.Equal([0], loadedChunkIndexes);
    }

    [Fact]
    public async Task Generate_With_Name_And_Query_Throws_InvalidArgument() {
        using var services = new ServiceCollection().BuildServiceProvider();
        var handler = new GenerateHandler<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>(
            new Schemata.Messaging.Skeleton.Runtime.InProcessRequestDispatcher(services),
            services);
        var request = GenerateRequest();
        request.Name = "reports/daily";

        await Assert.ThrowsAsync<InvalidArgumentException>(async () => {
            await handler.HandleAsync(request, Advice(), default);
        });
    }

    [Fact]
    public async Task Generate_Without_Operation_Service_Throws_FailedPrecondition() {
        using var services = new ServiceCollection().BuildServiceProvider();
        var handler = new GenerateHandler<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>(
            new Schemata.Messaging.Skeleton.Runtime.InProcessRequestDispatcher(services),
            services);

        var previous = CultureInfo.CurrentUICulture;
        try {
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            var exception = await Assert.ThrowsAsync<FailedPreconditionException>(() =>
                handler.HandleAsync(GenerateRequest(sync: true), Advice(), default));

            Assert.Equal("Report generation requires an operation service.", exception.Message);
        } finally {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public async Task Generate_Request_Flows_Through_Collection_Method_Pipeline() {
        var handler = new PipelineHandler();
        var request = new GenerateReportRequest { Name = "reports/daily" };
        var collection = new ServiceCollection();
        collection.AddSingleton(Mock.Of<IRepository<SchemataReport>>(MockBehavior.Strict));
        var registry   = new Schemata.Core.Building.ResourceRegistry();
        registry.Add(new ResourceAttribute(typeof(SchemataReport)), ReportResourceRegistration<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>.ReportMethods);
        collection.AddSingleton(registry);
        collection.AddInProcessRequestDispatcher();
        collection.AddKeyedSingleton<IRequestHandler<GenerateReportRequest, Operation>>((typeof(SchemataReport), "generate"), handler);
        collection.AddSingleton(sp => new ResourceMethodOperationHandler<SchemataReport, GenerateReportRequest, Operation>(
            sp.GetRequiredService<IRepository<SchemataReport>>(), sp, sp.GetRequiredService<InProcessRequestDispatcher>()));
        collection.AddSingleton<
            IRequestHandler<ResourceMethodRequest<SchemataReport, GenerateReportRequest, Operation>, Operation>,
            ResourceMethodDispatchHandler<SchemataReport, GenerateReportRequest, Operation>>();
        using var services = collection.BuildServiceProvider();
        var operation = services.GetRequiredService<ResourceMethodOperationHandler<SchemataReport, GenerateReportRequest, Operation>>();

        var response = await operation.InvokeAsync("generate", null, request, null, default);

        Assert.Same(request, handler.Request);
        Assert.Same(response, handler.Response);
    }

    private static GenerateReportRequest GenerateRequest(bool persist = false, bool sync = false) {
        return new() {
            Name    = persist ? ReportTestHost.TestReportName : null,
            Persist = persist,
            Sync    = sync,
            Query   = new() { Sources = [new() { Alias = "r", Name = "rows" }] },
        };
    }

    private static SchemataReportSnapshotChunk Chunk(int index) {
        var rows = Enumerable.Range(index * 1_000, 1_000)
                             .Select(value => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> {
                                 ["value"] = value,
                             })
                             .ToList();
        return new() {
            Index    = index,
            RowCount = rows.Count,
            Rows     = JsonSerializer.Serialize(rows, SchemataJson.Default),
        };
    }

    private sealed class PipelineHandler : IRequestHandler<GenerateReportRequest, Operation>
    {
        internal GenerateReportRequest? Request { get; private set; }

        internal Operation Response { get; } = new();

        public Task<Operation> HandleAsync(
            GenerateReportRequest request,
AdviceContext context,
            CancellationToken ct = default
        ) {
            Request = request;
            return Task.FromResult(Response);
        }
    }


    private static Mock<IReportSnapshotStore> CreateSnapshotStore(
        SchemataReportSnapshot                  snapshot,
        IReadOnlyList<SchemataReportSnapshotChunk> chunks,
        List<int>                               loadedChunkIndexes
    ) {
        var store = new Mock<IReportSnapshotStore>(MockBehavior.Strict);
        store.Setup(value => value.ListAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .Returns((string _, CancellationToken _) => ReportTestRows.ToAsync([snapshot]));
        store.Setup(value => value.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .Returns((string snapshotName, CancellationToken _) =>
                 ValueTask.FromResult<SchemataReportSnapshot?>(snapshotName == snapshot.CanonicalName ? snapshot : null));
        store.Setup(value => value.GetChunkAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
             .Returns((string snapshotName, int index, CancellationToken _) => {
                 loadedChunkIndexes.Add(index);
                 return ValueTask.FromResult<SchemataReportSnapshotChunk?>(
                     snapshotName == snapshot.CanonicalName ? chunks.SingleOrDefault(chunk => chunk.Index == index) : null);
             });
        store.Setup(value => value.ReadRowsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .Returns((string _, CancellationToken _) =>
                 ReportTestRows.ToAsync(Array.Empty<IReadOnlyDictionary<string, object?>>()));
        return store;
    }

    private static AdviceContext Advice() => new(new ServiceCollection().BuildServiceProvider());
}
