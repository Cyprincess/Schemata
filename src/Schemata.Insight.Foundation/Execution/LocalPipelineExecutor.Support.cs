using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Abstractions.Errors;
using Schemata.Expressions.Skeleton;
using Schemata.Insight.Foundation.Planning;
using Schemata.Insight.Skeleton.Models;
using Schemata.Insight.Skeleton.Plan;
using Schemata.Insight.Skeleton;

namespace Schemata.Insight.Foundation.Execution;

public sealed partial class LocalPipelineExecutor
{
    internal static async Task<List<IReadOnlyDictionary<string, object?>>> Buffer(
        IAsyncEnumerable<IReadOnlyDictionary<string, object?>> rows,
        int cap,
        CancellationToken ct
    ) {
        var buffer = new List<IReadOnlyDictionary<string, object?>>();
        await foreach (var row in Scan(rows, cap, ct)) {
            buffer.Add(row);
        }

        return buffer;
    }

    internal static async IAsyncEnumerable<T> Scan<T>(
        IAsyncEnumerable<T> rows,
        int cap,
        [EnumeratorCancellation] CancellationToken ct
    ) {
        var scanned = 0;
        await foreach (var row in rows.WithCancellation(ct)) {
            if (scanned >= cap) {
                throw new InsightValidationException(InsightConstants.Reasons.InvalidArgument,
                    InsightResources.INSIGHT_SCAN_LIMIT_EXCEEDED,
                    new Dictionary<string, string?> { ["cap"] = cap.ToString(CultureInfo.InvariantCulture) });
            }

            scanned++;
            yield return row;
        }
    }

    private static IReadOnlyDictionary<string, object?> Merge(
        IReadOnlyDictionary<string, object?> left,
        IReadOnlyDictionary<string, object?> right
    ) {
        var merged = new Dictionary<string, object?>(left, StringComparer.Ordinal);
        foreach (var (key, value) in right) {
            merged[key] = value;
        }

        return merged;
    }

    private int MaxScan(string? language = null) {
        var options = _services.GetService<IOptions<SchemataInsightOptions>>()?.Value ?? new SchemataInsightOptions();
        return InsightLanguagePolicy.ScanCap(options, _services, language);
    }

    private IAsyncEnumerable<IReadOnlyDictionary<string, object?>> Apply(
        PlanNode                                              stage,
        IAsyncEnumerable<IReadOnlyDictionary<string, object?>> rows,
        CancellationToken ct,
        string? groupedAlias = null
    ) {
        return stage switch {
            FilterNode filter       => Filter(rows, filter, ct),
            ComputeNode compute     => Compute(rows, compute, ct),
            GroupNode group         => Group(rows, group, ct, groupedAlias),
            OrderNode order         => Order(rows, order, ct),
            LimitNode limit         => Limit(rows, limit, ct),
            SelectionNode selection => Select(rows, selection, ct),
            var _ => throw new InsightValidationException(InsightConstants.Reasons.Unimplemented,
                                                         InsightResources.INSIGHT_LOCAL_STAGE_REQUIRED, new Dictionary<string, string?> { ["stage"] = stage.GetType().Name }),
        };
    }

    private static async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> Normalize(
        IAsyncEnumerable<IReadOnlyDictionary<string, object?>> source,
        string                                                 alias,
        [EnumeratorCancellation] CancellationToken             ct
    ) {
        await foreach (var row in source.WithCancellation(ct)) {
            yield return new Dictionary<string, object?>(StringComparer.Ordinal) { [alias] = row };
        }
    }

    private static IReadOnlyDictionary<string, object?> Flatten(IReadOnlyDictionary<string, object?> row) {
        var flat = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in row) {
            if (value is IReadOnlyDictionary<string, object?> nested) {
                foreach (var (innerKey, innerValue) in nested) {
                    flat[innerKey] = innerValue;
                }
            } else {
                flat[key] = value;
            }
        }

        return flat;
    }

    private static object? Resolve(IReadOnlyDictionary<string, object?> row, string path) {
        return TryResolve(row, path, out var value) ? value : null;
    }

    private static bool TryResolve(IReadOnlyDictionary<string, object?> row, string path, out object? value) =>
        TryResolve(row, path.Split('.', StringSplitOptions.RemoveEmptyEntries), out value);

    private static bool TryResolve(IReadOnlyDictionary<string, object?> row, IReadOnlyList<string> segments, out object? value) {
        var first = 0;
        value = row;
        if (segments.Count > 1 && row is IQualifiedExpressionContext context
            && context.TryGetQualifiedMember(segments[0], segments[1], out var qualifiedValue)) {
            if (DynamicValues.IsMissing(qualifiedValue)) return false;
            value = qualifiedValue;
            first = 2;
        }
        for (var index = first; index < segments.Count; index++) {
            var segment = segments[index];
            if (value is not IReadOnlyDictionary<string, object?> map || !map.TryGetValue(segment, out value)) {
                value = null;
                return false;
            }
        }

        return true;
    }

    private static object? Aggregate(
        IReadOnlyList<IReadOnlyDictionary<string, object?>> bucket,
        Aggregation                                         aggregation
    ) {
        if (aggregation.Function is AggregationFunction.Count) {
            return bucket.Count;
        }

        var values = bucket.Select(row => Resolve(row, aggregation.Field)).Where(v => v is not null).ToArray();

        return aggregation.Function switch {
            AggregationFunction.CountDistinct => values.Distinct().Count(),
            AggregationFunction.Sum           => values.Sum(ToDouble),
            AggregationFunction.Avg           => values.Length == 0 ? null : values.Average(ToDouble),
            AggregationFunction.Min           => values.Length == 0 ? null : values.Min(RowComparer.Instance),
            AggregationFunction.Max           => values.Length == 0 ? null : values.Max(RowComparer.Instance),
            var _ => throw new InsightValidationException(InsightConstants.Reasons.InvalidArgument,
                                                         InsightResources.INSIGHT_AGGREGATION_UNSUPPORTED, new Dictionary<string, string?> { ["function"] = aggregation.Function.ToString() }),
        };
    }

    private static double ToDouble(object? value) {
        return Convert.ToDouble(value, CultureInfo.InvariantCulture);
    }

    private IExpressionCompiler Compiler(string language) {
        return _services.GetRequiredKeyedService<IExpressionCompiler>(language);
    }

    private static string LastSegment(string path) {
        var index = path.LastIndexOf('.');
        return index < 0 ? path : path[(index + 1)..];
    }

    private sealed class RowComparer : IComparer<object?>
    {
        public static readonly RowComparer Instance = new();

        public int Compare(object? x, object? y) {
            if (x is null) {
                return y is null ? 0 : -1;
            }

            if (y is null) {
                return 1;
            }

            return x is IComparable comparable && x.GetType() == y.GetType()
                ? comparable.CompareTo(y)
                : Comparer<double>.Default.Compare(ToDouble(x), ToDouble(y));
        }
    }
}
