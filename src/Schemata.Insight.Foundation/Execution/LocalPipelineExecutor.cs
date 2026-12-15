using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Expressions.Skeleton;
using Schemata.Insight.Skeleton.Models;
using Schemata.Insight.Skeleton.Plan;

namespace Schemata.Insight.Foundation.Execution;

/// <summary>
///     Runs the local relational stages a driver could not push, over dictionary rows with explicit
///     stage barriers. Source data lives nested under its source alias
///     (<c>{ "c": { "age": 36 } }</c>) so the shared dict-context expression compiler resolves
///     alias-qualified paths; synthetic compute, group-key, and aggregate columns live as root scalar
///     slots referenced by bare alias. The terminal selection stage flattens to the snake_case
///     response shape.
/// </summary>
public sealed partial class LocalPipelineExecutor
{
    private readonly IServiceProvider _services;

    /// <summary>Initializes the in-process pipeline executor that resolves keyed dict-context compilers from the provider.</summary>
    /// <param name="services">The provider resolving keyed dict-context compilers.</param>
    public LocalPipelineExecutor(IServiceProvider services) {
        _services = services;
    }

    /// <summary>
    ///     Normalizes the driver's flat rows into canonical alias-nested rows, then applies the local
    ///     stages in order and flattens the result.
    /// </summary>
    /// <param name="source">The driver's flat snake_case rows.</param>
    /// <param name="sourceAlias">The single source alias the rows belong to.</param>
    /// <param name="stages">The local stages, in plan order.</param>
    /// <param name="ct">A cancellation token.</param>
    public IAsyncEnumerable<IReadOnlyDictionary<string, object?>> RunAsync(
        IAsyncEnumerable<IReadOnlyDictionary<string, object?>> source,
        string sourceAlias,
        IReadOnlyList<PlanNode> stages,
        CancellationToken ct
    ) => RunLocalAsync(source, sourceAlias, stages, ct, null);

    private async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> RunLocalAsync(
        IAsyncEnumerable<IReadOnlyDictionary<string, object?>> source,
        string sourceAlias,
        IReadOnlyList<PlanNode> stages,
        [EnumeratorCancellation] CancellationToken ct,
        string? groupedAlias
    ) {
        var rows = Normalize(source, sourceAlias, ct);

        foreach (var stage in stages) {
            rows = Apply(stage, rows, ct, groupedAlias);
        }

        await foreach (var row in rows.WithCancellation(ct)) {
            yield return row;
        }
    }

    /// <summary>
    ///     Applies the stages over already-canonical (alias-nested) rows, skipping ingress
    ///     normalization. Used for rows produced by a join, which already carry every source alias.
    /// </summary>
    public async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> RunStagesAsync(
        IAsyncEnumerable<IReadOnlyDictionary<string, object?>> rows,
        IReadOnlyList<PlanNode>                                stages,
        [EnumeratorCancellation] CancellationToken             ct
    ) {
        foreach (var stage in stages) {
            rows = Apply(stage, rows, ct);
        }

        await foreach (var row in rows.WithCancellation(ct)) {
            yield return row;
        }
    }

    /// <summary>
    ///     Joins canonical rows in probe order, preserving the buffered side's order among matches.
    ///     Qualified equality keys can narrow the candidates; the compiled predicate decides matches.
    /// </summary>
    public async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> JoinAsync(
        IAsyncEnumerable<IReadOnlyDictionary<string, object?>> left,
        IAsyncEnumerable<IReadOnlyDictionary<string, object?>> right,
        JoinNode                                              join,
        [EnumeratorCancellation] CancellationToken             ct
    ) {
        var on = join.On;
        var kind = join.Kind;
        var compiler = Compiler(on.Language);
        var predicate = ExpressionCache.GetOrAddDelegate(
            compiler.Compile<IReadOnlyDictionary<string, object?>, bool>(on.Tree));

        var cap = MaxScan(on.Language);
        var buildRight = kind is not JoinKind.Right;
        var probe = Scan(buildRight ? left : right, cap, ct);
        var buffered = await Buffer(buildRight ? right : left, cap, ct);
        var matched = kind is JoinKind.Full ? new bool[buffered.Count] : null;
        var buildAliases = (buildRight ? join.Right : join.Left).SourceSet;
        var probeAliases = (buildRight ? join.Left : join.Right).SourceSet;
        var keys = compiler is IEquiJoinKeyProvider provider
            ? AlignKeys(provider.GetEqualityKeys(on.Tree), probeAliases, buildAliases)
            : [];
        var index = keys.Length == 0 ? null : Index(buffered, keys, probeAliases, ct);

        await foreach (var outer in probe.WithCancellation(ct)) {
            var any = false;
            var candidates = index is not null && TryHash(outer, keys, buildAliases, false, out var hash)
                ? index.GetValueOrDefault(hash) ?? (IReadOnlyList<int>)[]
                : null;
            var count = candidates?.Count ?? buffered.Count;
            for (var position = 0; position < count; position++) {
                ct.ThrowIfCancellationRequested();
                var i = candidates?[position] ?? position;
                var merged = buildRight ? Merge(outer, buffered[i]) : Merge(buffered[i], outer);
                if (!predicate(merged)) {
                    continue;
                }

                any = true;
                if (matched is not null) matched[i] = true;
                yield return merged;
            }

            if (!any && kind is JoinKind.Left or JoinKind.Right or JoinKind.Full) {
                yield return outer;
            }
        }

        if (matched is not null) {
            for (var i = 0; i < buffered.Count; i++) {
                if (!matched[i]) {
                    yield return buffered[i];
                }
            }
        }
    }

    private static EquiJoinKey[] AlignKeys(IReadOnlyList<EquiJoinKey> keys, IReadOnlySet<string> probe, IReadOnlySet<string> build) {
        if (keys.Count == 0) return [];

        var aligned = new EquiJoinKey[keys.Count];
        for (var i = 0; i < keys.Count; i++) {
            var key = keys[i];
            if (probe.Contains(key.LeftAlias) && build.Contains(key.RightAlias)) {
                aligned[i] = key;
            } else if (probe.Contains(key.RightAlias) && build.Contains(key.LeftAlias)) {
                aligned[i] = new(key.RightAlias, key.RightMember, key.LeftAlias, key.LeftMember);
            } else {
                return [];
            }
        }
        return aligned;
    }

    private static Dictionary<int, List<int>>? Index(
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        EquiJoinKey[] keys,
        IReadOnlySet<string> opposite,
        CancellationToken ct
    ) {
        var index = new Dictionary<int, List<int>>();
        for (var i = 0; i < rows.Count; i++) {
            ct.ThrowIfCancellationRequested();
            if (!TryHash(rows[i], keys, opposite, true, out var hash)) return null;
            if (!index.TryGetValue(hash, out var bucket)) index.Add(hash, bucket = []);
            bucket.Add(i);
        }
        return index;
    }

    private static bool TryHash(IReadOnlyDictionary<string, object?> row, EquiJoinKey[] keys,
        IReadOnlySet<string> opposite, bool build, out int hash) {
        hash = 0;
        if (!HasOrdinalKeys(row)) return false;
        // The merge gives right-hand slots precedence; a computed alias can shadow a source.
        foreach (var alias in opposite) {
            if (row.ContainsKey(alias)) return false;
        }

        var key = new HashCode();
        foreach (var field in keys) {
            var alias = build ? field.RightAlias : field.LeftAlias;
            var member = build ? field.RightMember : field.LeftMember;
            var container = DynamicValues.Member(row, alias);
            if (container is not null && !DynamicValues.IsMissing(container) && !HasOrdinalKeys(container)) return false;
            var value = DynamicValues.Member(container, member);
            switch (value) {
                case null:
                    key.Add(0);
                    break;
                case string text:
                    key.Add(text, StringComparer.Ordinal);
                    break;
                case bool flag:
                    key.Add(flag);
                    break;
                case byte or sbyte or short or ushort or int or uint or long or ulong or float or double:
                    // Mixed floating equality need not be transitive. Hash a numeric superset and
                    // use the language predicate to resolve collisions, including rounded integers.
                    key.Add(Convert.ToDouble(value, CultureInfo.InvariantCulture));
                    break;
                default:
                    // Decimal scale can change the conversion to double even for equal values.
                    // Fall back for decimals so mixed numeric comparisons also use the predicate.
                    if (!DynamicValues.IsMissing(value)) return false;
                    key.Add(1);
                    break;
            }
        }
        hash = key.ToHashCode();
        return true;
    }

    private static bool HasOrdinalKeys(object value) =>
        value is Dictionary<string, object?> map
            && (ReferenceEquals(map.Comparer, StringComparer.Ordinal)
                || ReferenceEquals(map.Comparer, EqualityComparer<string>.Default));
}
