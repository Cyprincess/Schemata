using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Schemata.Entity.Repository.Conversions;

namespace Schemata.Entity.EntityFrameworkCore.Conversions;

/// <summary>
///     Shared <see cref="ValueComparer{T}" /> instances for entity properties persisted as
///     a JSON column. EF Core requires a value comparer for mutable reference types so
///     change tracking detects in-place mutation; the snapshot deep-clones and the
///     equality check compares by content.
/// </summary>
public static class JsonValueComparers
{
    private static readonly MethodInfo CreateTypedMethod =
        typeof(JsonValueComparers).GetMethod(nameof(CreateTyped), 1, BindingFlags.Static | BindingFlags.NonPublic,
            null, Type.EmptyTypes, null)
        ?? throw new InvalidOperationException("Missing typed JSON comparer factory.");

    /// <summary>
    ///     Creates a comparer for a provider-managed JSON column property type.
    /// </summary>
    public static ValueComparer Create(Type type) {
        // Fast paths for the shapes that dominate entity JSON columns (annotations, display
        // names, descriptions, metadata, job variables, string tag lists). Nullable reference
        // annotations erase at runtime, so Dictionary<string, string?> resolves to the same
        // runtime type as Dictionary<string, string> and shares the same comparer.
        if (type == typeof(Dictionary<string, string>)) {
            return DictionaryStringString;
        }

        if (type == typeof(List<string>)) {
            return ListString;
        }

        return CreateTypedMethod.MakeGenericMethod(type).Invoke(null, null) is ValueComparer comparer
            ? comparer
            : throw new InvalidOperationException($"The JSON comparer factory did not return a comparer for '{type}'.");
    }

    /// <summary>
    ///     Comparer for a string-keyed, string-valued <see cref="Dictionary{TKey,TValue}" /> column.
    ///     Also serves <c>Dictionary&lt;string, string?&gt;</c> properties: nullable reference
    ///     annotations erase at runtime to the same type.
    /// </summary>
    public static readonly ValueComparer<Dictionary<string, string>?> DictionaryStringString = new(
        (a, b) => DictionaryEqual(a, b),
        v => DictionaryHash(v),
        v => DictionaryClone(v));

    /// <summary>Comparer for a <see cref="List{T}" /> of strings column.</summary>
    public static readonly ValueComparer<List<string>?> ListString = new(
        (a, b) => CollectionEqual(a, b),
        v => CollectionHash(v),
        v => ListClone(v));

    private static bool DictionaryEqual<TValue>(Dictionary<string, TValue>? a, Dictionary<string, TValue>? b) {
        if (ReferenceEquals(a, b)) {
            return true;
        }

        if (a is null || b is null) {
            return false;
        }

        if (a.Count != b.Count) {
            return false;
        }

        foreach (var kv in a) {
            if (!b.TryGetValue(kv.Key, out var other)) {
                return false;
            }

            if (!EqualityComparer<TValue>.Default.Equals(kv.Value, other)) {
                return false;
            }
        }

        return true;
    }

    private static bool CollectionEqual(ICollection<string>? a, ICollection<string>? b) {
        if (ReferenceEquals(a, b)) {
            return true;
        }

        if (a is null || b is null) {
            return false;
        }

        return a.SequenceEqual(b);
    }

    private static int DictionaryHash<TValue>(Dictionary<string, TValue>? value) {
        if (value is null) {
            return 0;
        }

        // Entry-order-independent combination: equal dictionaries hash equally regardless of
        // insertion order, matching DictionaryEqual.
        var hash = 0;
        foreach (var kv in value) {
            var entry = new HashCode();
            entry.Add(kv.Key);
            entry.Add(kv.Value);

            hash ^= entry.ToHashCode();
        }

        return hash;
    }

    private static int CollectionHash(ICollection<string>? value) {
        if (value is null) {
            return 0;
        }

        var hash = new HashCode();
        foreach (var item in value) {
            hash.Add(item);
        }

        return hash.ToHashCode();
    }

    private static Dictionary<string, TValue>? DictionaryClone<TValue>(Dictionary<string, TValue>? value) {
        return value is null ? null : new Dictionary<string, TValue>(value);
    }

    private static List<string>? ListClone(List<string>? value) {
        return value is null ? null : [..value];
    }

    private static ValueComparer<T?> CreateTyped<T>() {
        return new(
            (a, b) => JsonEqual(a, b),
            v => JsonHash(v),
            v => JsonClone(v));
    }

    // Equality, hashing and the snapshot share one content contract: the canonical JSON
    // representation. Nested lists, dictionaries and POCO values therefore compare by value,
    // so a deep-cloned snapshot of an unchanged value never reads as a change.
    private static bool JsonEqual<T>(T? a, T? b) {
        if (ReferenceEquals(a, b)) {
            return true;
        }

        if (a is null || b is null) {
            return false;
        }

        return string.Equals(JsonValueConverter.ToProvider(a), JsonValueConverter.ToProvider(b), StringComparison.Ordinal);
    }

    private static int JsonHash<T>(T? value) {
        return value is null ? 0 : JsonValueConverter.ToProvider(value).GetHashCode();
    }

    private static T? JsonClone<T>(T? value) {
        return value is null
            ? default
            : JsonValueConverter.FromProvider<T>(JsonValueConverter.ToProvider(value));
    }

}
