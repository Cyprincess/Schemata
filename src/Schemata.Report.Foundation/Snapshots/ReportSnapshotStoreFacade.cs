using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;

namespace Schemata.Report.Foundation.Snapshots;

/// <summary>
///     Delegates to the explicitly selected <see cref="IReportSnapshotStore" /> implementation (builder
///     <c>UseSnapshotStore&lt;TStore&gt;</c>) or the Foundation default. Applications replacing the
///     public interface directly own its complete contract.
/// </summary>
/// <typeparam name="TSnapshot">Persisted report-snapshot entity type.</typeparam>
public sealed class ReportSnapshotStoreFacade<TSnapshot>(
    IServiceProvider services
) : IReportSnapshotStore
    where TSnapshot : SchemataReportSnapshot, new()
{
    private IReportSnapshotStore Selected() {
        return services.GetKeyedService<IReportSnapshotStore>(ReportConstants.Services.Selected)
            ?? services.GetRequiredKeyedService<IReportSnapshotStore>(ReportConstants.Services.Default);
    }

    #region IReportSnapshotStore Members

    public async IAsyncEnumerable<SchemataReportSnapshot> ListAsync(
        string                                  reportName,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default
    ) {
        await foreach (var snapshot in Selected().ListAsync(reportName, ct)) {
            yield return snapshot;
        }
    }

    public ValueTask<SchemataReportSnapshot?> GetAsync(string snapshotName, CancellationToken ct = default) {
        return Selected().GetAsync(snapshotName, ct);
    }

    public ValueTask<SchemataReportSnapshotChunk?> GetChunkAsync(
        string            snapshotName,
        int               index,
        CancellationToken ct = default
    ) {
        return Selected().GetChunkAsync(snapshotName, index, ct);
    }

    public async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> ReadRowsAsync(
        string                                  snapshotName,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default
    ) {
        await foreach (var row in Selected().ReadRowsAsync(snapshotName, ct)) {
            yield return row;
        }
    }

    #endregion
}
