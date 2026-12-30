using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Insight.Skeleton.Plan;

namespace Schemata.Insight.Foundation.Execution;

public sealed partial class LocalPipelineExecutor
{
    private async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> Order(
        IAsyncEnumerable<IReadOnlyDictionary<string, object?>> rows,
        OrderNode                                             order,
        [EnumeratorCancellation] CancellationToken             ct
    ) {
        var buffer = await Buffer(rows, MaxScan(), ct);

        IOrderedEnumerable<IReadOnlyDictionary<string, object?>>? sorted = null;
        foreach (var key in order.Keys) {
            object? SelectKey(IReadOnlyDictionary<string, object?> row) =>
                TryResolve(row, key.Path, out var value) ? value : null;

            sorted = (sorted, key.Descending) switch {
                (null, false)  => buffer.OrderBy(SelectKey, RowComparer.Instance),
                (null, true)   => buffer.OrderByDescending(SelectKey, RowComparer.Instance),
                ({ } s, false) => s.ThenBy(SelectKey, RowComparer.Instance),
                ({ } s, true)  => s.ThenByDescending(SelectKey, RowComparer.Instance),
            };
        }

        foreach (var row in (IEnumerable<IReadOnlyDictionary<string, object?>>?)sorted ?? buffer) {
            yield return row;
        }
    }
}
