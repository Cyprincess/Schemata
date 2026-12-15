using System.Collections.Concurrent;
using System.Collections.Generic;

namespace Schemata.Entity.Cache;

/// <summary>
///     Scoped context mapping active query contexts within a single DI scope to the
///     generation-qualified cache keys captured before database execution.
/// </summary>
public sealed class QueryCacheContext
{
    private readonly ConcurrentDictionary<object, string> _snapshots = new(ReferenceEqualityComparer.Instance);

    public bool TryGetKey(object context, out string? key) {
        return _snapshots.TryGetValue(context, out key);
    }

    internal bool TryAddKey(object context, string key) => _snapshots.TryAdd(context, key);

    internal bool TryTakeKey(object context, out string? key) => _snapshots.TryRemove(context, out key);

    internal void Remove(object context) => _snapshots.TryRemove(context, out _);
}
