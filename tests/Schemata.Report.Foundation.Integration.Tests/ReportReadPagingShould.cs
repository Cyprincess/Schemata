using Schemata.Report.Testing;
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
using Schemata.Dispatch;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Resource.Foundation.Handlers;
using Schemata.Report.Foundation;
using Schemata.Report.Skeleton;
using Schemata.Resource.Foundation;
using Schemata.Scheduling.Skeleton;
using Xunit;

using Schemata.Report.Skeleton.Models;
using Schemata.Report.Foundation.Commands;
using Schemata.Report.Foundation.Handlers;
using Schemata.Report.Foundation.Snapshots;
using Schemata.Report.Foundation.Jobs;
using Schemata.Report.Skeleton.Entities;

using Schemata.Abstractions.Advisors;
namespace Schemata.Report.Foundation.Integration.Tests;

public sealed class ReportReadPagingShould
{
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

    private static AdviceContext Advice() => new(Mock.Of<IServiceProvider>());
}
