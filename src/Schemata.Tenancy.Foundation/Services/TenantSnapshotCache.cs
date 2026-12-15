using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Tenancy.Foundation.Handlers;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;

namespace Schemata.Tenancy.Foundation.Services;

/// <summary>
///     Shared short-TTL snapshot store backing <see cref="TenantSnapshotCache{TTenant}" /> across
///     scopes with deep-cloned snapshots and targeted per-tenant/host invalidation fencing.
/// </summary>
/// <typeparam name="TTenant">The tenant entity type.</typeparam>
public sealed class TenantSnapshotStore<TTenant>(
    IOptions<SchemataTenancyOptions> options,
    TimeProvider?                    time = null
)
    where TTenant : SchemataTenant
{
    private readonly Dictionary<Guid, SnapshotEntry>                                       _byId              = new();
    private readonly Dictionary<string, SnapshotEntry>                                     _byHost            = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, long>                                                _invalidatedById   = new();
    private readonly Dictionary<string, long>                                              _invalidatedByHost = new(StringComparer.Ordinal);
    private readonly Queue<(bool IsId, Guid Id, string? Host, long Version, long ExpireTicks)> _invalidationQueue = new();
    private readonly object                                                                _gate              = new();
    private readonly IOptions<SchemataTenancyOptions>                                      _options           = options;
    private readonly TimeProvider                                                          _time              = time ?? TimeProvider.System;
    private          long                                                                  _version;
    private          long                                                                  _minTrackedVersion;

    internal long CaptureVersion() {
        lock (_gate) {
            return _version;
        }
    }

    internal bool TryGetById(Guid id, out TTenant? tenant, out long version) {
        lock (_gate) {
            version = _version;
            if (_options.Value.SnapshotCacheExpiration <= TimeSpan.Zero) {
                tenant = null;
                return false;
            }

            if (_byId.TryGetValue(id, out var entry)) {
                if (_time.GetUtcNow() < entry.ExpiresAt) {
                    tenant = TenantSnapshotCloner.Clone(entry.Tenant);
                    return true;
                }

                _byId.Remove(id);
            }

            tenant = null;
            return false;
        }
    }

    internal bool TryGetByHost(string normalizedHost, out TTenant? tenant, out long version) {
        lock (_gate) {
            version = _version;
            if (_options.Value.SnapshotCacheExpiration <= TimeSpan.Zero) {
                tenant = null;
                return false;
            }

            if (_byHost.TryGetValue(normalizedHost, out var entry)) {
                if (_time.GetUtcNow() < entry.ExpiresAt) {
                    tenant = TenantSnapshotCloner.Clone(entry.Tenant);
                    return true;
                }

                _byHost.Remove(normalizedHost);
            }

            tenant = null;
            return false;
        }
    }

    internal bool TryPublish(TTenant tenant, long expectedVersion, string? normalizedHost = null) {
        var expiration = _options.Value.SnapshotCacheExpiration;
        var snapshot   = expiration > TimeSpan.Zero ? TenantSnapshotCloner.Clone(tenant) : null;
        lock (_gate) {
            if (IsInvalidatedSinceLocked(tenant.Uid, normalizedHost, expectedVersion)) {
                return false;
            }

            if (snapshot is not null) {
                var entry = new SnapshotEntry(snapshot, _time.GetUtcNow() + expiration);
                _byId[snapshot.Uid] = entry;
                if (normalizedHost is not null) {
                    _byHost[normalizedHost] = entry;
                }
            }

            return true;
        }
    }

    internal bool IsInvalidatedSince(Guid id, string? normalizedHost, long capturedVersion) {
        lock (_gate) {
            return IsInvalidatedSinceLocked(id, normalizedHost, capturedVersion);
        }
    }

    internal void Invalidate(TTenant tenant, IEnumerable<string?>? hosts = null) {
        var now         = _time.GetUtcNow();
        var expiration  = _options.Value.SnapshotCacheExpiration;
        var retainUntil = now + (expiration > TimeSpan.FromMinutes(5) ? expiration : TimeSpan.FromMinutes(5));
        var expireTicks = retainUntil.UtcTicks;

        lock (_gate) {
            _version++;
            var seq = _version;

            _byId.Remove(tenant.Uid);
            _invalidatedById[tenant.Uid] = seq;
            _invalidationQueue.Enqueue((true, tenant.Uid, null, seq, expireTicks));

            if (hosts is not null) {
                foreach (var host in hosts) {
                    var normalized = TenantHostNormalizer.Normalize(host);
                    if (normalized is not null) {
                        _byHost.Remove(normalized);
                        _invalidatedByHost[normalized] = seq;
                        _invalidationQueue.Enqueue((false, Guid.Empty, normalized, seq, expireTicks));
                    }
                }
            }

            List<string>? staleHosts = null;
            foreach (var pair in _byHost) {
                if (pair.Value.Tenant.Uid == tenant.Uid) {
                    (staleHosts ??= []).Add(pair.Key);
                }
            }

            if (staleHosts is not null) {
                foreach (var key in staleHosts) {
                    _byHost.Remove(key);
                    _invalidatedByHost[key] = seq;
                    _invalidationQueue.Enqueue((false, Guid.Empty, key, seq, expireTicks));
                }
            }

            PruneInvalidationsLocked(now.UtcTicks);
        }
    }

    private bool IsInvalidatedSinceLocked(Guid id, string? normalizedHost, long capturedVersion) {
        if (capturedVersion < _minTrackedVersion) {
            return true;
        }

        if (_invalidatedById.TryGetValue(id, out var idSeq) && idSeq > capturedVersion) {
            return true;
        }

        if (normalizedHost is not null
         && _invalidatedByHost.TryGetValue(normalizedHost, out var hostSeq)
         && hostSeq > capturedVersion) {
            return true;
        }

        return false;
    }

    private void PruneInvalidationsLocked(long nowTicks) {
        while (_invalidationQueue.TryPeek(out var head) && head.ExpireTicks <= nowTicks) {
            _invalidationQueue.Dequeue();
            if (head.IsId) {
                if (_invalidatedById.TryGetValue(head.Id, out var currentSeq) && currentSeq == head.Version) {
                    _invalidatedById.Remove(head.Id);
                    if (head.Version > _minTrackedVersion) {
                        _minTrackedVersion = head.Version;
                    }
                }
            } else if (head.Host is not null
                    && _invalidatedByHost.TryGetValue(head.Host, out var currentSeq)
                    && currentSeq == head.Version) {
                _invalidatedByHost.Remove(head.Host);
                if (head.Version > _minTrackedVersion) {
                    _minTrackedVersion = head.Version;
                }
            }
        }
    }

    private sealed class SnapshotEntry(TTenant tenant, DateTimeOffset expiresAt)
    {
        public TTenant        Tenant    { get; } = tenant;
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
    }
}

/// <summary>
///     Per-scope tenant lookup cache providing deep-isolated intra-request reuse together with
///     optional short-TTL shared snapshots via <see cref="TenantSnapshotStore{TTenant}" />.
/// </summary>
/// <typeparam name="TTenant">The tenant entity type.</typeparam>
public sealed class TenantSnapshotCache<TTenant>
    where TTenant : SchemataTenant
{
    private readonly object                              _gate         = new();
    private readonly Dictionary<Guid, ScopedEntry>       _scopedById   = new();
    private readonly Dictionary<string, ScopedEntry>     _scopedByHost = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, long>              _localInvalidatedById   = new();
    private readonly Dictionary<string, long>            _localInvalidatedByHost = new(StringComparer.Ordinal);
    private readonly TenantSnapshotStore<TTenant>?       _shared;
    private          long                                _localVersion;

    public TenantSnapshotCache() : this(shared: null) { }

    [ActivatorUtilitiesConstructor]
    public TenantSnapshotCache(TenantSnapshotStore<TTenant>? shared) {
        _shared = shared;
    }

    public long CaptureVersion() {
        if (_shared is not null) {
            return _shared.CaptureVersion();
        }

        lock (_gate) {
            return _localVersion;
        }
    }

    public bool TryGetById(Guid id, out TTenant? tenant) {
        lock (_gate) {
            if (_scopedById.TryGetValue(id, out var cached)) {
                if (!IsInvalidatedSinceLocked(id, null, cached.CapturedVersion)) {
                    tenant = TenantSnapshotCloner.Clone(cached.Tenant);
                    return true;
                }

                _scopedById.Remove(id);
            }
        }

        if (_shared is not null && _shared.TryGetById(id, out var shared, out var sharedVersion) && shared is not null) {
            var stored = TenantSnapshotCloner.Clone(shared);
            lock (_gate) {
                if (!IsInvalidatedSinceLocked(id, null, sharedVersion)) {
                    _scopedById[id] = new(stored, sharedVersion);
                }
            }

            tenant = shared;
            return true;
        }

        tenant = null;
        return false;
    }

    public bool TryGetByHost(string normalizedHost, out TTenant? tenant) {
        lock (_gate) {
            if (_scopedByHost.TryGetValue(normalizedHost, out var cached)) {
                if (!IsInvalidatedSinceLocked(cached.Tenant.Uid, normalizedHost, cached.CapturedVersion)) {
                    tenant = TenantSnapshotCloner.Clone(cached.Tenant);
                    return true;
                }

                _scopedByHost.Remove(normalizedHost);
            }
        }

        if (_shared is not null && _shared.TryGetByHost(normalizedHost, out var shared, out var sharedVersion) && shared is not null) {
            var stored = TenantSnapshotCloner.Clone(shared);
            lock (_gate) {
                if (!IsInvalidatedSinceLocked(stored.Uid, normalizedHost, sharedVersion)) {
                    var entry = new ScopedEntry(stored, sharedVersion);
                    _scopedByHost[normalizedHost] = entry;
                    _scopedById[stored.Uid]       = entry;
                }
            }

            tenant = shared;
            return true;
        }

        tenant = null;
        return false;
    }

    public void Set(TTenant tenant, string? normalizedHost = null) {
        TrySet(tenant, CaptureVersion(), normalizedHost);
    }

    public bool TrySet(TTenant tenant, long expectedVersion, string? normalizedHost = null) {
        ArgumentNullException.ThrowIfNull(tenant);

        var snapshot = TenantSnapshotCloner.Clone(tenant);
        if (_shared is not null && !_shared.TryPublish(snapshot, expectedVersion, normalizedHost)) {
            return false;
        }

        lock (_gate) {
            if (IsInvalidatedSinceLocked(snapshot.Uid, normalizedHost, expectedVersion)) {
                return false;
            }

            var entry = new ScopedEntry(snapshot, expectedVersion);
            _scopedById[snapshot.Uid] = entry;
            if (normalizedHost is not null) {
                _scopedByHost[normalizedHost] = entry;
            }
        }

        return true;
    }

    public void Invalidate(TTenant tenant, IEnumerable<string?>? hosts = null) {
        ArgumentNullException.ThrowIfNull(tenant);

        lock (_gate) {
            _localVersion++;
            var seq = _localVersion;

            _scopedById.Remove(tenant.Uid);
            _localInvalidatedById[tenant.Uid] = seq;

            if (hosts is not null) {
                foreach (var host in hosts) {
                    var normalized = TenantHostNormalizer.Normalize(host);
                    if (normalized is not null) {
                        _scopedByHost.Remove(normalized);
                        _localInvalidatedByHost[normalized] = seq;
                    }
                }
            }

            List<string>? staleHosts = null;
            foreach (var pair in _scopedByHost) {
                if (pair.Value.Tenant.Uid == tenant.Uid) {
                    (staleHosts ??= []).Add(pair.Key);
                }
            }

            if (staleHosts is not null) {
                foreach (var key in staleHosts) {
                    _scopedByHost.Remove(key);
                    _localInvalidatedByHost[key] = seq;
                }
            }
        }

        _shared?.Invalidate(tenant, hosts);
    }

    private bool IsInvalidatedSinceLocked(Guid id, string? normalizedHost, long capturedVersion) {
        if (_shared is not null) {
            return _shared.IsInvalidatedSince(id, normalizedHost, capturedVersion);
        }

        if (_localInvalidatedById.TryGetValue(id, out var idSeq) && idSeq > capturedVersion) {
            return true;
        }

        if (normalizedHost is not null
         && _localInvalidatedByHost.TryGetValue(normalizedHost, out var hostSeq)
         && hostSeq > capturedVersion) {
            return true;
        }

        return false;
    }

    private readonly record struct ScopedEntry(TTenant Tenant, long CapturedVersion);
}

internal static class TenantSnapshotCloner
{
    private static readonly ConcurrentDictionary<Type, bool>       ImmutabilityCache = new();
    private static readonly ConcurrentDictionary<Type, FieldInfo[]> InstanceFields    = new();
    private static readonly ConcurrentDictionary<Type, Func<object, Dictionary<object, object>, object?>?> SpecialCloners = new();

    private static readonly MethodInfo CloneListMethod =
        typeof(TenantSnapshotCloner).GetMethod(nameof(CloneListTyped), BindingFlags.NonPublic | BindingFlags.Static)
     ?? throw new InvalidOperationException("Missing list clone helper.");

    private static readonly MethodInfo CloneDictionaryMethod =
        typeof(TenantSnapshotCloner).GetMethod(nameof(CloneDictionaryTyped), BindingFlags.NonPublic | BindingFlags.Static)
     ?? throw new InvalidOperationException("Missing dictionary clone helper.");

    private static readonly MethodInfo CloneHashSetMethod =
        typeof(TenantSnapshotCloner).GetMethod(nameof(CloneHashSetTyped), BindingFlags.NonPublic | BindingFlags.Static)
     ?? throw new InvalidOperationException("Missing hashset clone helper.");

    private static readonly MethodInfo CloneReadOnlyCollectionMethod =
        typeof(TenantSnapshotCloner).GetMethod(nameof(CloneReadOnlyCollectionTyped), BindingFlags.NonPublic | BindingFlags.Static)
     ?? throw new InvalidOperationException("Missing ReadOnlyCollection clone helper.");

    private static readonly MethodInfo CloneReadOnlyDictionaryMethod =
        typeof(TenantSnapshotCloner).GetMethod(nameof(CloneReadOnlyDictionaryTyped), BindingFlags.NonPublic | BindingFlags.Static)
     ?? throw new InvalidOperationException("Missing ReadOnlyDictionary clone helper.");

    private static readonly MethodInfo CloneImmutableArrayMethod =
        typeof(TenantSnapshotCloner).GetMethod(nameof(CloneImmutableArrayTyped), BindingFlags.NonPublic | BindingFlags.Static)
     ?? throw new InvalidOperationException("Missing ImmutableArray clone helper.");

    private static readonly MethodInfo CloneImmutableListMethod =
        typeof(TenantSnapshotCloner).GetMethod(nameof(CloneImmutableListTyped), BindingFlags.NonPublic | BindingFlags.Static)
     ?? throw new InvalidOperationException("Missing ImmutableList clone helper.");

    private static readonly MethodInfo CloneImmutableHashSetMethod =
        typeof(TenantSnapshotCloner).GetMethod(nameof(CloneImmutableHashSetTyped), BindingFlags.NonPublic | BindingFlags.Static)
     ?? throw new InvalidOperationException("Missing ImmutableHashSet clone helper.");

    private static readonly MethodInfo CloneImmutableDictionaryMethod =
        typeof(TenantSnapshotCloner).GetMethod(nameof(CloneImmutableDictionaryTyped), BindingFlags.NonPublic | BindingFlags.Static)
     ?? throw new InvalidOperationException("Missing ImmutableDictionary clone helper.");

    internal static TTenant Clone<TTenant>(TTenant source)
        where TTenant : SchemataTenant {
        var visited = new Dictionary<object, object>(ReferenceEqualityComparer.Instance);
        if (CloneObject(source, visited) is not TTenant copy) {
            throw new InvalidOperationException($"Unable to clone tenant snapshot of type '{source.GetType()}'.");
        }

        return copy;
    }

    private static bool IsImmutable(Type type) {
        return ImmutabilityCache.GetOrAdd(type, static candidate => ComputeIsImmutable(candidate, []));
    }

    private static bool ComputeIsImmutable(Type type, HashSet<Type> visiting) {
        if (type.IsPrimitive
         || type.IsEnum
         || type == typeof(string)
         || type == typeof(decimal)
         || type == typeof(DateTime)
         || type == typeof(DateTimeOffset)
         || type == typeof(TimeSpan)
         || type == typeof(Guid)
         || type == typeof(Half)
         || type == typeof(Int128)
         || type == typeof(UInt128)
         || type == typeof(DateOnly)
         || type == typeof(TimeOnly)
         || type == typeof(Uri)
         || type == typeof(Version)
         || typeof(Type).IsAssignableFrom(type)
         || typeof(MemberInfo).IsAssignableFrom(type)
         || typeof(Delegate).IsAssignableFrom(type)) {
            return true;
        }

        if (Nullable.GetUnderlyingType(type) is { } underlying) {
            return ComputeIsImmutable(underlying, visiting);
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ImmutableArray<>)) {
            return ComputeIsImmutable(type.GetGenericArguments()[0], visiting);
        }

        if (!type.IsValueType) {
            return false;
        }

        if (!visiting.Add(type)) {
            return false;
        }

        try {
            foreach (var field in GetFields(type)) {
                if (!ComputeIsImmutable(field.FieldType, visiting)) {
                    return false;
                }
            }

            return true;
        } finally {
            visiting.Remove(type);
        }
    }

    private static FieldInfo[] GetFields(Type type) {
        return InstanceFields.GetOrAdd(type, static candidate => {
            var fields = new List<FieldInfo>();
            for (var current = candidate; current is not null && current != typeof(object) && current != typeof(ValueType); current = current.BaseType) {
                fields.AddRange(current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
            }

            return [.. fields];
        });
    }

    private static object? CloneObject(object? value, Dictionary<object, object> visited) {
        if (value is null) {
            return null;
        }

        var type = value.GetType();
        if (IsImmutable(type)) {
            return value;
        }

        if (type.IsValueType) {
            if (GetSpecialCloner(type) is { } structCloner) {
                return structCloner(value, visited);
            }

            return CloneMutableStruct(type, value, visited);
        }

        if (visited.TryGetValue(value, out var existing)) {
            return existing;
        }

        if (value is CultureInfo culture) {
            var clonedCulture = culture.IsReadOnly ? culture : (CultureInfo)culture.Clone();
            visited[value] = clonedCulture;
            return clonedCulture;
        }

        if (value is Array array) {
            return CloneArray(array, visited);
        }

        if (GetSpecialCloner(type) is { } specialCloner) {
            return specialCloner(value, visited);
        }

        var copy = RuntimeHelpers.GetUninitializedObject(type);
        visited[value] = copy;
        foreach (var field in GetFields(type)) {
            field.SetValue(copy, CloneObject(field.GetValue(value), visited));
        }

        return copy;
    }

    private static object CloneMutableStruct(Type type, object boxedSource, Dictionary<object, object> visited) {
        var copy = RuntimeHelpers.GetUninitializedObject(type);
        foreach (var field in GetFields(type)) {
            field.SetValue(copy, CloneObject(field.GetValue(boxedSource), visited));
        }

        return copy;
    }

    private static Array CloneArray(Array source, Dictionary<object, object> visited) {
        var elementType = source.GetType().GetElementType();
        if (elementType is null || IsImmutable(elementType)) {
            var shallow = (Array)source.Clone();
            visited[source] = shallow;
            return shallow;
        }

        if (source.Rank == 1) {
            var clone = Array.CreateInstance(elementType, source.Length);
            visited[source] = clone;
            for (var i = 0; i < source.Length; i++) {
                clone.SetValue(CloneObject(source.GetValue(i), visited), i);
            }

            return clone;
        }

        var lengths = new int[source.Rank];
        var indices = new int[source.Rank];
        for (var d = 0; d < source.Rank; d++) {
            lengths[d] = source.GetLength(d);
        }

        var multi = Array.CreateInstance(elementType, lengths);
        visited[source] = multi;
        CopyArrayDimension(source, multi, indices, 0, visited);
        return multi;
    }

    private static void CopyArrayDimension(
        Array                      source,
        Array                      target,
        int[]                      indices,
        int                        dimension,
        Dictionary<object, object> visited
    ) {
        var length = source.GetLength(dimension);
        for (var i = 0; i < length; i++) {
            indices[dimension] = i;
            if (dimension == source.Rank - 1) {
                target.SetValue(CloneObject(source.GetValue(indices), visited), indices);
            } else {
                CopyArrayDimension(source, target, indices, dimension + 1, visited);
            }
        }
    }

    private static Func<object, Dictionary<object, object>, object?>? GetSpecialCloner(Type type) {
        return SpecialCloners.GetOrAdd(type, static candidate => {
            if (!candidate.IsGenericType) {
                return null;
            }

            var def  = candidate.GetGenericTypeDefinition();
            var args = candidate.GetGenericArguments();

            if (def == typeof(List<>)) {
                var method = CloneListMethod.MakeGenericMethod(args);
                return (value, visited) => method.Invoke(null, [value, visited]);
            }

            if (def == typeof(Dictionary<,>)) {
                var method = CloneDictionaryMethod.MakeGenericMethod(args);
                return (value, visited) => method.Invoke(null, [value, visited]);
            }

            if (def == typeof(HashSet<>)) {
                var method = CloneHashSetMethod.MakeGenericMethod(args);
                return (value, visited) => method.Invoke(null, [value, visited]);
            }

            if (def == typeof(ReadOnlyCollection<>)) {
                var method = CloneReadOnlyCollectionMethod.MakeGenericMethod(args);
                return (value, visited) => method.Invoke(null, [value, visited]);
            }

            if (def == typeof(ReadOnlyDictionary<,>)) {
                var method = CloneReadOnlyDictionaryMethod.MakeGenericMethod(args);
                return (value, visited) => method.Invoke(null, [value, visited]);
            }

            if (def == typeof(ImmutableArray<>)) {
                var method = CloneImmutableArrayMethod.MakeGenericMethod(args);
                return (value, visited) => method.Invoke(null, [value, visited]);
            }

            if (def == typeof(ImmutableList<>)) {
                var method = CloneImmutableListMethod.MakeGenericMethod(args);
                return (value, visited) => method.Invoke(null, [value, visited]);
            }

            if (def == typeof(ImmutableHashSet<>)) {
                var method = CloneImmutableHashSetMethod.MakeGenericMethod(args);
                return (value, visited) => method.Invoke(null, [value, visited]);
            }

            if (def == typeof(ImmutableDictionary<,>)) {
                var method = CloneImmutableDictionaryMethod.MakeGenericMethod(args);
                return (value, visited) => method.Invoke(null, [value, visited]);
            }

            return null;
        });
    }

    private static T CloneTyped<T>(T value, Dictionary<object, object> visited) {
        if (value is null) {
            return default!;
        }

        if (CloneObject(value, visited) is T cloned) {
            return cloned;
        }

        throw new InvalidOperationException($"Unable to clone value of type '{typeof(T)}'.");
    }

    private static List<T> CloneListTyped<T>(List<T> source, Dictionary<object, object> visited) {
        var clone = new List<T>(source.Count);
        visited[source] = clone;
        foreach (var item in source) {
            clone.Add(CloneTyped(item, visited));
        }

        return clone;
    }

    private static Dictionary<TKey, TValue> CloneDictionaryTyped<TKey, TValue>(
        Dictionary<TKey, TValue>   source,
        Dictionary<object, object> visited
    ) where TKey : notnull {
        var clone = new Dictionary<TKey, TValue>(source.Count, source.Comparer);
        visited[source] = clone;
        foreach (var pair in source) {
            clone.Add(CloneTyped(pair.Key, visited), CloneTyped(pair.Value, visited));
        }

        return clone;
    }

    private static HashSet<T> CloneHashSetTyped<T>(HashSet<T> source, Dictionary<object, object> visited) {
        var clone = new HashSet<T>(source.Count, source.Comparer);
        visited[source] = clone;
        foreach (var item in source) {
            clone.Add(CloneTyped(item, visited));
        }

        return clone;
    }

    private static ReadOnlyCollection<T> CloneReadOnlyCollectionTyped<T>(
        ReadOnlyCollection<T>      source,
        Dictionary<object, object> visited
    ) {
        var list  = new List<T>(source.Count);
        var clone = new ReadOnlyCollection<T>(list);
        visited[source] = clone;
        foreach (var item in source) {
            list.Add(CloneTyped(item, visited));
        }

        return clone;
    }

    private static ReadOnlyDictionary<TKey, TValue> CloneReadOnlyDictionaryTyped<TKey, TValue>(
        ReadOnlyDictionary<TKey, TValue> source,
        Dictionary<object, object>       visited
    ) where TKey : notnull {
        var comparer = TryGetReadOnlyDictionaryComparer(source);
        var dict     = new Dictionary<TKey, TValue>(source.Count, comparer);
        var clone    = new ReadOnlyDictionary<TKey, TValue>(dict);
        visited[source] = clone;
        foreach (var pair in source) {
            dict.Add(CloneTyped(pair.Key, visited), CloneTyped(pair.Value, visited));
        }

        return clone;
    }

    private static IEqualityComparer<TKey>? TryGetReadOnlyDictionaryComparer<TKey, TValue>(
        ReadOnlyDictionary<TKey, TValue> source
    ) where TKey : notnull {
        IDictionary<TKey, TValue>? current = source;
        HashSet<object>?           visited = null;

        while (current is ReadOnlyDictionary<TKey, TValue> ro) {
            visited ??= new(ReferenceEqualityComparer.Instance);
            if (!visited.Add(ro)) {
                return null;
            }

            if (ReadOnlyDictionaryAccessor<TKey, TValue>.InnerDictionaryProperty?.GetValue(ro) is not IDictionary<TKey, TValue> inner) {
                return null;
            }

            current = inner;
        }

        if (current is Dictionary<TKey, TValue> dict) {
            return dict.Comparer;
        }

        if (current.GetType().GetProperty("Comparer", BindingFlags.Instance | BindingFlags.Public)?.GetValue(current) is IEqualityComparer<TKey> comparer) {
            return comparer;
        }

        if (current.GetType().GetProperty("KeyComparer", BindingFlags.Instance | BindingFlags.Public)?.GetValue(current) is IEqualityComparer<TKey> keyComparer) {
            return keyComparer;
        }

        return null;
    }

    private static class ReadOnlyDictionaryAccessor<TKey, TValue>
        where TKey : notnull
    {
        internal static readonly PropertyInfo? InnerDictionaryProperty =
            typeof(ReadOnlyDictionary<TKey, TValue>).GetProperty("Dictionary", BindingFlags.Instance | BindingFlags.NonPublic);
    }

    private static ImmutableArray<T> CloneImmutableArrayTyped<T>(
        ImmutableArray<T>          source,
        Dictionary<object, object> visited
    ) {
        if (source.IsDefaultOrEmpty || IsImmutable(typeof(T))) {
            return source;
        }

        var builder = ImmutableArray.CreateBuilder<T>(source.Length);
        foreach (var item in source) {
            builder.Add(CloneTyped(item, visited));
        }

        return builder.MoveToImmutable();
    }

    private static ImmutableList<T> CloneImmutableListTyped<T>(
        ImmutableList<T>           source,
        Dictionary<object, object> visited
    ) {
        if (source.IsEmpty || IsImmutable(typeof(T))) {
            visited[source] = source;
            return source;
        }

        var builder = ImmutableList.CreateBuilder<T>();
        foreach (var item in source) {
            builder.Add(CloneTyped(item, visited));
        }

        var clone = builder.ToImmutable();
        visited[source] = clone;
        return clone;
    }

    private static ImmutableHashSet<T> CloneImmutableHashSetTyped<T>(
        ImmutableHashSet<T>        source,
        Dictionary<object, object> visited
    ) {
        if (source.IsEmpty || IsImmutable(typeof(T))) {
            visited[source] = source;
            return source;
        }

        var builder = ImmutableHashSet.CreateBuilder(source.KeyComparer);
        foreach (var item in source) {
            builder.Add(CloneTyped(item, visited));
        }

        var clone = builder.ToImmutable();
        visited[source] = clone;
        return clone;
    }

    private static ImmutableDictionary<TKey, TValue> CloneImmutableDictionaryTyped<TKey, TValue>(
        ImmutableDictionary<TKey, TValue> source,
        Dictionary<object, object>        visited
    ) where TKey : notnull {
        if (source.IsEmpty || (IsImmutable(typeof(TKey)) && IsImmutable(typeof(TValue)))) {
            visited[source] = source;
            return source;
        }

        var builder = ImmutableDictionary.CreateBuilder(source.KeyComparer, source.ValueComparer);
        foreach (var pair in source) {
            builder.Add(CloneTyped(pair.Key, visited), CloneTyped(pair.Value, visited));
        }

        var clone = builder.ToImmutable();
        visited[source] = clone;
        return clone;
    }
}
