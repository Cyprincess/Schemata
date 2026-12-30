using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions;
using Schemata.Abstractions.Errors;
using Schemata.Expressions.Skeleton;
using Schemata.Insight.Foundation.Materialization;
using Schemata.Insight.Foundation.Planning;
using Schemata.Insight.Skeleton.Plan;
using Schemata.Insight.Skeleton;

namespace Schemata.Insight.Foundation.Execution;

public sealed partial class LocalPipelineExecutor
{
    private async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> Select(
        IAsyncEnumerable<IReadOnlyDictionary<string, object?>> rows,
        SelectionNode                                         selection,
        [EnumeratorCancellation] CancellationToken             ct
    ) {
        var computed = new List<(string Alias, Func<IReadOnlyDictionary<string, object?>, object> Value)>();
        foreach (var item in selection.Items) {
            if (item.Kind is not SelectionKind.Expression || item.Expression is not { } expression) {
                continue;
            }

            computed.Add((item.Alias, ExpressionCache.GetOrAddDelegate(
                Compiler(expression.Language)
                   .Compile<IReadOnlyDictionary<string, object?>, object>(expression.Tree))));
        }

        await foreach (var row in rows.WithCancellation(ct)) {
            if (selection.Items.IsDefaultOrEmpty) {
                yield return Flatten(row);
                continue;
            }

            var projected = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var item in selection.Items) {
                switch (item.Kind) {
                    case SelectionKind.Field when item.FieldPath is { } path:
                        projected[item.Alias] = Resolve(row, path);
                        break;
                    case SelectionKind.Nested when item.Nested is not null:
                        projected[item.Alias] = await ProjectNested(row, item, ct);
                        break;
                }
            }

            foreach (var (alias, value) in computed) {
                projected[alias] = value(row);
            }

            yield return projected;
        }
    }

    private async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ProjectNested(
        IReadOnlyDictionary<string, object?> parent,
        SelectionItem                        item,
        CancellationToken                    ct
    ) {
        if (item.Nested is not { } nested) {
            throw new InsightValidationException(InsightConstants.Reasons.Unimplemented,
                                                 InsightResources.INSIGHT_NESTED_STAGE_REQUIRED,
                                                 new Dictionary<string, string?> { ["node"] = item.Alias });
        }

        var (childAlias, childStages, driverName) = LowerChild(nested);
        var rawChildren = FindChildren(parent, item, driverName);

        var projected = new List<IReadOnlyDictionary<string, object?>>(rawChildren.Count);
        await foreach (var child in RunLocalAsync(ToAsync(rawChildren, ct), childAlias, childStages, ct, childAlias)) {
            projected.Add(child);
        }

        return projected;
    }

    private static (string Alias, IReadOnlyList<PlanNode> Stages, string DriverName) LowerChild(PlanNode root) {
        var stages = new List<PlanNode>();
        var node   = root;
        while (node is not SourceNode) {
            stages.Add(node);
            node = node switch {
                FilterNode filter       => filter.Input,
                OrderNode order         => order.Input,
                LimitNode limit         => limit.Input,
                ComputeNode compute     => compute.Input,
                GroupNode group         => group.Input,
                SelectionNode selection => selection.Input,
                var _ => throw new InsightValidationException(InsightConstants.Reasons.Unimplemented,
                                                             InsightResources.INSIGHT_NESTED_STAGE_REQUIRED, new Dictionary<string, string?> { ["node"] = node.GetType().Name }),
            };
        }

        stages.Reverse();
        var source = (SourceNode)node;
        return (source.Alias, stages, source.Config.DriverName);
    }

    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> FindChildren(
        IReadOnlyDictionary<string, object?> parent,
        SelectionItem                        item,
        string                               driverName
    ) {
        var (source, path) = AnchorSource(parent, item);

        if (source.TryGetValue(item.Alias, out var pushed)) {
            return ToChildRows(pushed, item, driverName);
        }

        if (path is not null && TryResolve(source, path, out var resolved)) {
            return ToChildRows(resolved, item, driverName);
        }

        throw new InsightValidationException(InsightConstants.Reasons.Unimplemented,
                                             InsightResources.INSIGHT_NESTED_COLLECTION_MISSING,
                                             new Dictionary<string, string?> {
                                                 ["driver"] = driverName,
                                                 ["alias"]  = item.Alias,
                                                 ["field"]  = item.FieldPath,
                                             });
    }

    private static (IReadOnlyDictionary<string, object?> Source, string? Path) AnchorSource(
        IReadOnlyDictionary<string, object?> parent,
        SelectionItem                        item
    ) {
        var path = item.FieldPath;
        if (path is not null) {
            var separator = path.IndexOf('.');
            var first     = separator < 0 ? path : path[..separator];
            if (parent.TryGetValue(first, out var prefixed)
             && prefixed is IReadOnlyDictionary<string, object?> anchored) {
                return (anchored, separator < 0 ? null : path[(separator + 1)..]);
            }
        }

        IReadOnlyDictionary<string, object?>? single = null;
        var count = 0;
        foreach (var (_, value) in parent) {
            if (value is IReadOnlyDictionary<string, object?> candidate) {
                single = candidate;
                count++;
            }
        }

        if (count == 1 && single is not null) {
            return (single, path);
        }

        throw new InsightValidationException(InsightConstants.Reasons.InvalidArgument,
                                             InsightResources.INSIGHT_NESTED_ANCHOR_INVALID,
                                             new Dictionary<string, string?> {
                                                 ["alias"]  = item.Alias,
                                                 ["field"]  = item.FieldPath,
                                             });
    }

    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> ToChildRows(object? value, SelectionItem item, string driverName) {
        return value switch {
            null => [],
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows => rows,
            string => throw NonCollection(item),
            IReadOnlyDictionary<string, object?> => throw NonCollection(item),
            System.Collections.IEnumerable children => RowMaterializer.ToChildRows(children),
            var _ => throw NonCollection(item),
        };
    }

    private static InsightValidationException NonCollection(SelectionItem item) {
        return new(InsightConstants.Reasons.InvalidArgument,
                   InsightResources.INSIGHT_NESTED_NOT_COLLECTION,
                   new Dictionary<string, string?> {
                       ["alias"]  = item.Alias,
                       ["field"]  = item.FieldPath,
                   });
    }

    private static async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> ToAsync(
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        [EnumeratorCancellation] CancellationToken          ct
    ) {
        foreach (var row in rows) {
            ct.ThrowIfCancellationRequested();
            yield return row;
        }

        await Task.CompletedTask;
    }
}
