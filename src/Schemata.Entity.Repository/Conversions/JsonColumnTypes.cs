using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;

namespace Schemata.Entity.Repository.Conversions;

/// <summary>
///     Shared JSON-column type detection for repository provider bridges.
/// </summary>
public static class JsonColumnTypes
{
    private static readonly HashSet<Type> Scalars = [
        typeof(string),
        typeof(bool),
        typeof(char),
        typeof(sbyte),
        typeof(byte),
        typeof(short),
        typeof(ushort),
        typeof(int),
        typeof(uint),
        typeof(long),
        typeof(ulong),
        typeof(float),
        typeof(double),
        typeof(decimal),
        typeof(Guid),
        typeof(DateTime),
        typeof(DateTimeOffset),
        typeof(TimeSpan),
    ];

    /// <summary>
    ///     Returns whether <paramref name="type" /> is a supported scalar JSON value type.
    ///     Enums qualify as scalars: their underlying integral value round-trips through JSON.
    /// </summary>
    public static bool IsScalar(Type type) {
        return Scalars.Contains(type) || type.IsEnum;
    }

    /// <summary>
    ///     Returns whether <paramref name="type" /> is a supported dictionary or collection
    ///     shape for a provider-managed JSON column.
    /// </summary>
    public static bool IsSupported(Type type) {
        if (type == typeof(string)) {
            return false;
        }

        if (IsSupportedDictionary(type)) {
            return true;
        }

        return TryGetCollectionElement(type) is { } element
            && element != typeof(byte)
            && IsScalarOrNullableScalar(element);
    }

    /// <summary>Recognizes a direct JSON string collection selector and a losslessly bindable member value.</summary>
    public static MemberExpression? FindStringCollection<TEntity>(Expression<Func<TEntity, object?>> collection, string value) {
        var body = collection.Body is UnaryExpression { NodeType: ExpressionType.Convert, Type: var type, Operand: var operand }
            && type == typeof(object) ? operand : collection.Body;
        if (body is not MemberExpression member || member.Expression != collection.Parameters[0]
         || TryGetCollectionElement(member.Type) != typeof(string)) return null;

        for (var i = 0; i < value.Length; i++) {
            if (!char.IsSurrogate(value[i])) continue;
            if (!char.IsSurrogatePair(value, i)) return null;
            i++;
        }
        return member;
    }

    private static bool IsSupportedDictionary(Type type) {
        if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(Dictionary<,>)) {
            return false;
        }

        var arguments = type.GetGenericArguments();
        var key       = arguments[0];
        var value     = arguments[1];

        return Nullable.GetUnderlyingType(key) is null
            && IsScalar(key)
            && IsScalarOrNullableScalar(value);
    }

    private static bool IsScalarOrNullableScalar(Type type) {
        return IsScalar(Nullable.GetUnderlyingType(type) ?? type);
    }

    public static bool IsStringCollection(Type type) => TryGetCollectionElement(type) == typeof(string);

    private static Type? TryGetCollectionElement(Type type) {
        if (type.IsArray) {
            return type.GetElementType();
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ICollection<>)) {
            return type.GetGenericArguments()[0];
        }

        return type.GetInterfaces()
                   .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICollection<>))
                   .Select(i => i.GetGenericArguments()[0])
                   .FirstOrDefault();
    }
}
