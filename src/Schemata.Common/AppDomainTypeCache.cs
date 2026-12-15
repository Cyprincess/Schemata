using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace Schemata.Common;

/// <summary>
///     Caches type and public member metadata in the current <see cref="AppDomain" />.
/// </summary>
public static class AppDomainTypeCache
{
    private const BindingFlags InstanceMembers = BindingFlags.Public | BindingFlags.Instance;
    private const BindingFlags StaticMembers = BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy;

    private static readonly ConcurrentDictionary<RuntimeTypeHandle, FrozenDictionary<string, PropertyInfo>> Properties = new();
    private static readonly ConcurrentDictionary<RuntimeTypeHandle, FrozenDictionary<string, FieldInfo>> Fields = new();
    private static readonly ConcurrentDictionary<RuntimeTypeHandle, FrozenDictionary<string, PropertyInfo>> StaticProperties = new();
    private static readonly ConcurrentDictionary<RuntimeTypeHandle, ImmutableList<PropertyInfo>> WritableProperties = new();

    /// <summary>
    ///     Gets a read-only snapshot of exported types in loaded assemblies. Readers overlapping
    ///     a refresh can see the preceding published snapshot; each assembly is published as a whole.
    /// </summary>
    public static IEnumerable<Type> GetAllTypes() { return TypeIndex.Refresh().ExportedTypes; }

    /// <summary>
    ///     Resolves a type by full or assembly-qualified name, discovering late-loaded assemblies
    ///     on a cache miss. The first indexed type retains its unqualified name when names collide.
    /// </summary>
    /// <param name="name">The case-sensitive type name.</param>
    /// <returns>The type, or <see langword="null" /> if not found.</returns>
    public static Type? GetType(string name) {
        if (TypeIndex.Current.Names.TryGetValue(name, out var type)) {
            return type;
        }

        if (ResolveType(name) is { } resolved) {
            return TypeIndex.Remember(name, resolved);
        }

        var snapshot = TypeIndex.Current;
        return snapshot.Names.GetValueOrDefault(name) ?? snapshot.FullNameFallbacks.GetValueOrDefault(name);
    }

    private static Type? ResolveType(string name) {
        if (Type.GetType(name, false) is { } resolved) {
            return resolved;
        }

        var snapshot = TypeIndex.Refresh();
        if (snapshot.Names.TryGetValue(name, out var indexed)) {
            return indexed;
        }

        foreach (var assembly in snapshot.Assemblies) {
            if (assembly.GetType(name, false) is { } candidate) {
                return candidate;
            }
        }

        foreach (var assembly in snapshot.IncompleteAssemblies) {
            try {
                if (assembly.GetType(name, false) is { } candidate) {
                    return candidate;
                }
            } catch (FileNotFoundException) {
                // A missing dependency can prevent this particular type from loading.
                continue;
            }
        }

        return null;
    }

    /// <summary>Gets public instance properties by name, excluding indexers.</summary>
    public static IReadOnlyDictionary<string, PropertyInfo> GetProperties(Type type) {
        return Properties.GetOrAdd(type.TypeHandle,
            static (_, t) => CreateMemberDictionary(EnumerateProperties(t, InstanceMembers)), type);
    }

    /// <summary>Gets public instance fields by name.</summary>
    public static IReadOnlyDictionary<string, FieldInfo> GetFields(Type type) {
        return Fields.GetOrAdd(type.TypeHandle,
            static (_, t) => CreateMemberDictionary(t.GetFields(InstanceMembers)), type);
    }

    /// <summary>Gets non-indexed public instance properties with a getter and a setter.</summary>
    public static IReadOnlyList<PropertyInfo> GetWritableProperties(Type type) {
        return WritableProperties.GetOrAdd(type.TypeHandle,
            static (_, t) => GetProperties(t).Values.Where(static p => p is { CanRead: true, CanWrite: true }).ToImmutableList(),
            type);
    }

    /// <summary>Gets a public instance property by exact name, excluding indexers.</summary>
    public static PropertyInfo? GetProperty(Type type, string name) {
        return GetProperties(type).GetValueOrDefault(name);
    }

    /// <summary>Gets a public instance field by exact name.</summary>
    public static FieldInfo? GetField(Type type, string name) {
        return GetFields(type).GetValueOrDefault(name);
    }

    /// <summary>Gets a public instance member by exact name, preferring properties over fields.</summary>
    public static MemberInfo? GetMember(Type type, string name) {
        return GetProperty(type, name) is { } property ? property : GetField(type, name);
    }

    /// <summary>Gets a public static property by exact name, including inherited properties.</summary>
    public static PropertyInfo? GetStaticProperty(Type type, string name) {
        var properties = StaticProperties.GetOrAdd(type.TypeHandle,
            static (_, t) => CreateMemberDictionary(EnumerateProperties(t, StaticMembers)), type);
        return properties.GetValueOrDefault(name);
    }

    private static IEnumerable<PropertyInfo> EnumerateProperties(Type type, BindingFlags flags) {
        var properties = type.GetProperties(flags);
        if (type.IsInterface) {
            properties = [..properties, ..type.GetInterfaces().SelectMany(parent => parent.GetProperties(flags))];
        }
        return properties.Where(static property => property.GetIndexParameters().Length == 0);
    }

    private static FrozenDictionary<string, T> CreateMemberDictionary<T>(IEnumerable<T> members) where T : MemberInfo {
        var dictionary = new Dictionary<string, T>(StringComparer.Ordinal);
        var ordered = members.OrderByDescending(member => GetInheritanceDepth(member.DeclaringType))
                             .ThenBy(member => member.DeclaringType?.FullName, StringComparer.Ordinal)
                             .ThenBy(member => member.MetadataToken);
        foreach (var member in ordered) {
            dictionary.TryAdd(member.Name, member);
        }
        return dictionary.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static int GetInheritanceDepth(Type? type) {
        if (type is null) {
            return 0;
        }
        if (type.IsInterface) {
            return type.GetInterfaces().Length;
        }

        var depth = 0;
        for (var current = type; current.BaseType is { } parent; current = parent) {
            depth++;
        }
        return depth;
    }

    private sealed record Snapshot(
        ImmutableDictionary<string, Type> Names,
        ImmutableDictionary<string, Type> FullNameFallbacks,
        ImmutableList<Type> ExportedTypes,
        ImmutableHashSet<Assembly> Assemblies,
        ImmutableList<Assembly> IncompleteAssemblies,
        long Generation
    );

    private static class TypeIndex
    {
        private static readonly object PublicationLock = new();
        private static readonly object DiscoveryLock = new();
        private static readonly AsyncLocal<InitialDiscovery?> InitialScope = new();

        private static volatile Snapshot _snapshot = new(
            ImmutableDictionary<string, Type>.Empty, ImmutableDictionary<string, Type>.Empty, [], [], [], -1);

        private static long _loadGeneration;

        static TypeIndex() {
            AppDomain.CurrentDomain.AssemblyLoad += static (_, args) => {
                if (!args.LoadedAssembly.IsDynamic) {
                    Interlocked.Increment(ref _loadGeneration);
                }
            };
        }

        public static Snapshot Current => _snapshot;

        public static Type Remember(string name, Type type) {
            lock (PublicationLock) {
                var snapshot = _snapshot;
                if (snapshot.Names.TryGetValue(name, out var existing)) {
                    return existing;
                }

                var names = snapshot.Names.Add(name, type);
                if (type.AssemblyQualifiedName is { } qualified && !names.ContainsKey(qualified)) {
                    names = names.Add(qualified, type);
                }
                // A qualified result is useful by full name but cannot decide which loaded
                // assembly wins a bare lookup. Keep the association until that name is indexed.
                var fallbacks = snapshot.FullNameFallbacks.Remove(name);
                if (type.FullName is { } fullName && !names.ContainsKey(fullName) && !fallbacks.ContainsKey(fullName)) {
                    fallbacks = fallbacks.Add(fullName, type);
                }

                _snapshot = snapshot with { Names = names, FullNameFallbacks = fallbacks };
                return type;
            }
        }

        public static Snapshot Refresh() {
            var start = _snapshot;
            if (start.Generation < 0) {
                return Initialize();
            }
            if (start.Generation == Volatile.Read(ref _loadGeneration) && start.IncompleteAssemblies.IsEmpty) {
                return start;
            }

            if (Monitor.IsEntered(DiscoveryLock) || !Monitor.TryEnter(DiscoveryLock)) {
                return _snapshot;
            }

            try {
                return Discover();
            } finally {
                Monitor.Exit(DiscoveryLock);
            }
        }

        private static Snapshot Initialize() {
            // A loader callback can recurse into the cache, including through a flowed execution
            // context. Only independent cold readers wait for the first complete publication.
            if (InitialScope.Value is { IsActive: true }) {
                return _snapshot;
            }

            lock (DiscoveryLock) {
                if (_snapshot.Generation >= 0) {
                    return _snapshot;
                }

                var scope = new InitialDiscovery();
                InitialScope.Value = scope;
                try {
                    return Discover();
                } finally {
                    scope.IsActive = false;
                    InitialScope.Value = null;
                }
            }
        }

        private static Snapshot Discover() {
            var start = _snapshot;
            var assemblies = start.Assemblies.ToBuilder();
            var attempted = new HashSet<Assembly>();
            var additions = new List<Type>();
            var incomplete = ImmutableList.CreateBuilder<Assembly>();
            long generation;
            do {
                generation = Volatile.Read(ref _loadGeneration);
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()) {
                    if (assembly.IsDynamic || assemblies.Contains(assembly) || !attempted.Add(assembly)) {
                        continue;
                    }

                    Type[] types;
                    try {
                        types = assembly.GetExportedTypes();
                    } catch (Exception ex) when (ex is ReflectionTypeLoadException or FileNotFoundException) {
                        // Keep an incomplete assembly eligible for retry when its dependencies become available.
                        incomplete.Add(assembly);
                        continue;
                    }

                    assemblies.Add(assembly);
                    additions.AddRange(types);
                }
            } while (generation != Volatile.Read(ref _loadGeneration));

            lock (PublicationLock) {
                // Reflection can reenter type lookup via an assembly resolver. Preserve aliases
                // resolved during discovery by starting publication from the current snapshot.
                var current = _snapshot;
                var names = current.Names.ToBuilder();
                var fallbacks = current.FullNameFallbacks;
                foreach (var type in additions) {
                    if (type.FullName is { } fullName) {
                        names.TryAdd(fullName, type);
                        if (!fallbacks.IsEmpty) {
                            fallbacks = fallbacks.Remove(fullName);
                        }
                    }
                    if (type.AssemblyQualifiedName is { } qualified) {
                        names.TryAdd(qualified, type);
                    }
                }

                return _snapshot = new(names.ToImmutable(), fallbacks, current.ExportedTypes.AddRange(additions),
                    assemblies.ToImmutable(), incomplete.ToImmutable(), generation);
            }
        }

        private sealed class InitialDiscovery
        {
            public volatile bool IsActive = true;
        }
    }
}
