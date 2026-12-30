using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Schemata.Expressions.Skeleton;

namespace Schemata.Expressions.Cel;

public static class CelValues
{
    public static readonly IEqualityComparer<object> KeyComparer = new CelKeyComparer();

    private static readonly ConcurrentDictionary<Type, Func<object, IEnumerable<KeyValuePair<object, object?>>?>> MapAdapters = new();

    private static readonly EqualityComparer<(object Left, object Right)> CollectionPairComparer =
        EqualityComparer<(object Left, object Right)>.Create(
            static (a, b) => ReferenceEquals(a.Left, b.Left) && ReferenceEquals(a.Right, b.Right),
            static pair => HashCode.Combine(RuntimeHelpers.GetHashCode(pair.Left), RuntimeHelpers.GetHashCode(pair.Right)));

    public static object? Member(object? container, string name) {
        if (container is CelError error) {
            return error;
        }

        switch (container) {
            case IReadOnlyDictionary<string, object?> typed:
                return typed.TryGetValue(name, out var value) ? Normalize(value) : DynamicValues.Missing;
            case IDictionary<string, object?> mutable:
                return mutable.TryGetValue(name, out var entry) ? Normalize(entry) : DynamicValues.Missing;
            case IDictionary untyped:
                return untyped.Contains(name) ? Normalize(untyped[name]) : DynamicValues.Missing;
            case IReadOnlyDictionary<object, object?> objectKeyed:
                return objectKeyed.TryGetValue(name, out var found) ? Normalize(found) : DynamicValues.Missing;
            case CelTimestamp timestamp:
                return TimestampMember(timestamp, name, null);
            case CelDuration duration:
                return DurationMember(duration, name);
            default:
                return DynamicValues.Missing;
        }
    }

    public static object? QualifiedMember(object? container, string qualifier, string member) {
        if (container is IQualifiedExpressionContext context
            && context.TryGetQualifiedMember(qualifier, member, out var value)) return Normalize(value);
        return Member(Identifier(container, qualifier), member);
    }

    public static object? Identifier(object? container, string name) {
        var value = Member(container, name);
        return DynamicValues.IsMissing(value) ? Error($"undeclared reference to '{name}' (in container '')") : value;
    }

    public static bool IsTrue(object? value) { return value is true; }

    public static bool IsFalse(object? value) { return value is false; }

    public static object? PredicateResult(object? value) { return value is true; }

    public static object? ConditionalError(object? value) {
        if (value is CelError error) {
            return error;
        }

        return Error("no matching overload");
    }

    public static object? Has(object? value) {
        return value is CelError ? value : !DynamicValues.IsMissing(value);
    }

    public static object? Not(object? value) {
        return value switch {
            CelError => value,
            bool flag => !flag,
            _ => Error("no matching overload"),
        };
    }

    public static object? Negate(object? value) {
        try {
            return value switch {
                CelError => value,
                long i => checked(-i),
                ulong => Error("no matching overload"),
                double d => -d,
                _ => Error("no matching overload"),
            };
        } catch (OverflowException) {
            return Error("overflow");
        }
    }

    public static object? And(object? left, object? right) {
        if (left is false || right is false) {
            return false;
        }

        if (left is true && right is true) {
            return true;
        }

        if (left is CelError le) {
            return le;
        }

        if (right is CelError re) {
            return re;
        }

        return Error("no matching overload");
    }

    public static object? Or(object? left, object? right) {
        if (left is true || right is true) {
            return true;
        }

        if (left is false && right is false) {
            return false;
        }

        if (left is CelError le) {
            return le;
        }

        if (right is CelError re) {
            return re;
        }

        return Error("no matching overload");
    }

    public static object? Add(object? left, object? right) {
        if (FirstError(left, right) is { } error) {
            return error;
        }

        try {
            return (left, right) switch {
                (long l, long r) => checked(l + r),
                (ulong l, ulong r) => checked(l + r),
                (double l, double r) => l + r,
                (CelTimestamp l, CelDuration r) => AddDuration(l, r),
                (CelDuration l, CelTimestamp r) => AddDuration(r, l),
                (CelDuration l, CelDuration r) => AddDurations(l, r),
                (string l, string r) => l + r,
                (byte[] l, byte[] r) => l.Concat(r).ToArray(),
                (IReadOnlyList<object?> l, IReadOnlyList<object?> r) => l.Concat(r).ToList(),
                _ => Error("no matching overload"),
            };
        } catch (OverflowException) {
            return Error("overflow");
        }
    }

    public static object? Subtract(object? left, object? right) {
        if (FirstError(left, right) is { } error) {
            return error;
        }

        try {
            return (left, right) switch {
                (long l, long r)                 => checked(l - r),
                (ulong l, ulong r)               => checked(l - r),
                (double l, double r)             => l - r,
                (CelTimestamp l, CelTimestamp r) => SubtractTimestamps(l, r),
                (CelTimestamp l, CelDuration r)  => AddDuration(l, new(-r.Seconds, -r.Nanos)),
                (CelDuration l, CelDuration r)   => SubtractDurations(l, r),
                _                                => Error("no matching overload"),
            };
        } catch (OverflowException) {
            return Error("overflow");
        }
    }

    public static object? Multiply(object? left, object? right) {
        if (FirstError(left, right) is { } error) {
            return error;
        }

        try {
            return (left, right) switch {
                (long l, long r) => checked(l * r),
                (ulong l, ulong r) => checked(l * r),
                (double l, double r) => l * r,
                _ => Error("no matching overload"),
            };
        } catch (OverflowException) {
            return Error("overflow");
        }
    }

    public static object? Divide(object? left, object? right) {
        if (FirstError(left, right) is { } error) {
            return error;
        }

        try {
            return (left, right) switch {
                (long, 0L) => Error("divide by zero"),
                (ulong, 0UL) => Error("divide by zero"),
                (long l, long r) => checked(l / r),
                (ulong l, ulong r) => checked(l / r),
                (double l, double r) => l / r,
                _ => Error("no matching overload"),
            };
        } catch (OverflowException) {
            return Error("overflow");
        }
    }

    public static object? Modulo(object? left, object? right) {
        if (FirstError(left, right) is { } error) {
            return error;
        }

        try {
            return (left, right) switch {
                (long, 0L) => Error("modulus by zero"),
                (ulong, 0UL) => Error("modulus by zero"),
                (long l, long r) => checked(l % r),
                (ulong l, ulong r) => checked(l % r),
                _ => Error("no matching overload"),
            };
        } catch (OverflowException) {
            return Error("overflow");
        }
    }

    public static object? Equal(object? left, object? right) {
        if (FirstError(left, right) is { } error) {
            return error;
        }

        return StructuralEqual(left, right);
    }

    internal static bool StructuralEqual(object? left, object? right) {
        return EqualValue(left, right);
    }

    public static object? NotEqual(object? left, object? right) {
        var equal = Equal(left, right);
        return equal is bool value ? !value : equal;
    }

    public static object? Less(object? left, object? right) { return CompareResult(left, right, c => c < 0); }

    public static object? LessOrEqual(object? left, object? right) { return CompareResult(left, right, c => c <= 0); }

    public static object? Greater(object? left, object? right) { return CompareResult(left, right, c => c > 0); }

    public static object? GreaterOrEqual(object? left, object? right) { return CompareResult(left, right, c => c >= 0); }

    public static object? Contains(object? source, object? value) {
        if (FirstError(source, value) is { } error) {
            return error;
        }

        if (source is string text && value is string fragment) {
            return text.Contains(fragment, StringComparison.Ordinal);
        }

        if (source is IEnumerable list && source is (IReadOnlyList<object?> or IList) and not byte[]) {
            return ContainsElement(list, value);
        }

        if (source is IReadOnlyDictionary<object, object?> map) {
            if (value is null) {
                return Error("no such key");
            }

            return map.ContainsKey(value);
        }

        return Error("no matching overload");
    }

    internal static object ContainsElement(IEnumerable source, object? value) {
        foreach (var item in source) {
            var equal = Equal(item, value);
            if (equal is true or CelError) {
                return equal;
            }
        }

        return false;
    }

    public static object? Index(object? source, object? index) {
        if (FirstError(source, index) is { } error) {
            return error;
        }

        if (source is IReadOnlyList<object?> list) {
            if (!TryIndex(index, list.Count, out var i)) {
                return Error("invalid_argument");
            }

            return list[i];
        }

        if (source is string text) {
            var runes = text.EnumerateRunes().ToList();
            if (!TryIndex(index, runes.Count, out var i)) {
                return Error("invalid_argument");
            }

            return runes[i].ToString();
        }

        if (source is IReadOnlyDictionary<object, object?> map) {
            if (index is null) {
                return Error("no such key");
            }

            return map.TryGetValue(index, out var value) ? value : Error("no such key");
        }

        return Error("no matching overload");
    }

    public static object? List(params object?[] values) {
        return values.Any(IsError) ? values.First(IsError) : values.ToList();
    }

    public static object? Map(params object?[] entries) {
        var map = new Dictionary<object, object?>(KeyComparer);
        for (var i = 0; i < entries.Length; i += 2) {
            if (FirstError(entries[i], entries[i + 1]) is { } error) {
                return error;
            }

            var key = entries[i];
            if (key is null) {
                return Error("invalid_argument");
            }

            map[key] = entries[i + 1];
        }

        return map;
    }

    public static object? Size(object? value) {
        return value switch {
            CelError => value,
            string text => (long)StringSize(text),
            byte[] bytes => (long)bytes.Length,
            IReadOnlyList<object?> list => (long)list.Count,
            IReadOnlyDictionary<object, object?> map => (long)map.Count,
            _ => Error("no matching overload"),
        };
    }

    internal static int StringSize(string value) {
        var count = 0;
        foreach (var _ in value.EnumerateRunes()) {
            count++;
        }

        return count;
    }

    public static object? StartsWith(object? value, object? prefix) {
        return StringBinary(value, prefix, static (s, a) => s.StartsWith(a, StringComparison.Ordinal));
    }

    public static object? EndsWith(object? value, object? suffix) {
        return StringBinary(value, suffix, static (s, a) => s.EndsWith(a, StringComparison.Ordinal));
    }

    public static object? Matches(object? value, object? pattern) {
        if (FirstError(value, pattern) is { } error) {
            return error;
        }

        if (value is not string text || pattern is not string regex) {
            return Error("no matching overload");
        }

        try {
            return Regex.IsMatch(text, regex, RegexOptions.None, TimeSpan.FromMilliseconds(100));
        } catch (ArgumentException ex) {
            return Error(ex.Message);
        } catch (RegexMatchTimeoutException ex) {
            return Error(ex.Message);
        }
    }

    public static object? Convert(string name, object? value) {
        if (value is CelError) {
            return value;
        }

        return name switch {
            "dyn" => value,
            "type" => TypeOf(value),
            "int" => ToInt(value),
            "uint" => ToUInt(value),
            "double" => ToDouble(value),
            "string" => ToStringValue(value),
            "bytes" => ToBytes(value),
            "bool" => ToBool(value),
            "timestamp" => ToTimestamp(value),
            "duration" => ToDuration(value),
            _ => Error("no matching overload"),
        };
    }

    public static object? Call(string name, object? target, params object?[] args) {
        if (target is CelError) {
            return target;
        }

        if (args.FirstOrDefault(IsError) is { } error) {
            return error;
        }

        return name switch {
            "contains" when args.Length == 1 => Contains(target, args[0]),
            "startsWith" when args.Length == 1 => StartsWith(target, args[0]),
            "endsWith" when args.Length == 1 => EndsWith(target, args[0]),
            "matches" when args.Length == 1 => Matches(target, args[0]),
            "size" when args.Length == 0 => Size(target),
            "getFullYear" => TimeMember(target, "getFullYear", args),
            "getMonth" => TimeMember(target, "getMonth", args),
            "getDate" => TimeMember(target, "getDate", args),
            "getDayOfMonth" => TimeMember(target, "getDayOfMonth", args),
            "getDayOfWeek" => TimeMember(target, "getDayOfWeek", args),
            "getDayOfYear" => TimeMember(target, "getDayOfYear", args),
            "getHours" => TimeMember(target, "getHours", args),
            "getMinutes" => TimeMember(target, "getMinutes", args),
            "getSeconds" => TimeMember(target, "getSeconds", args),
            "getMilliseconds" => TimeMember(target, "getMilliseconds", args),
            _ => Error("no matching overload"),
        };
    }

    private static object? TimeMember(object? target, string name, object?[] args) {
        return target switch {
            CelDuration duration when args.Length == 0 => DurationMember(duration, name),
            CelTimestamp => TimestampMember(target, name, args),
            _ => Error("no matching overload"),
        };
    }

    public static object? UnknownFunction(string name) { return Error("unbound function"); }

    internal static object? Normalize(object? value) {
        HashSet<object>? path = null;
        return Visit(value);

        object? Visit(object? item) {
            if (item is null || (item is not (IReadOnlyDictionary<string, object?> or IDictionary<string, object?> or IEnumerable<object?>)
             && (item is not IList || item is byte[] || !item.GetType().GetInterfaces().Any(IsTypedSequence)))) {
                return NormalizeScalar(item);
            }

            path ??= new(ReferenceEqualityComparer.Instance);
            if (!path.Add(item)) return item;
            try {
                return item switch {
                    IReadOnlyDictionary<string, object?> map => map.ToDictionary(pair => (object)pair.Key, pair => Visit(pair.Value), KeyComparer),
                    IDictionary<string, object?> map => map.ToDictionary(pair => (object)pair.Key, pair => Visit(pair.Value), KeyComparer),
                    IEnumerable<object?> list => list.Select(Visit).ToList(),
                    _ => ((IList)item).Cast<object?>().Select(Visit).ToList(),
                };
            } finally {
                path.Remove(item);
            }
        }

        static bool IsTypedSequence(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>);
    }

    internal static object? NormalizeScalar(object? value) => value switch {
        int i => (long)i,
        short i => (long)i,
        sbyte i => (long)i,
        byte i => (long)i,
        uint u => (ulong)u,
        ushort u => (ulong)u,
        float f => (double)f,
        var other => other,
    };

    public static object? Exists(object? source, Func<object?, object?> predicate) =>
        MacroSourceError(source) ?? Quantify(Iterate(source), predicate, true);

    public static object? All(object? source, Func<object?, object?> predicate) =>
        MacroSourceError(source) ?? Quantify(Iterate(source), predicate, false);

    internal static object Quantify<T>(IEnumerable<T> source, Func<T, object?> predicate, bool dominant) {
        CelError? error = null;
        foreach (var item in source) {
            var result = predicate(item);
            if (result is bool match && match == dominant) {
                return dominant;
            }

            error ??= result as CelError ?? InvalidPredicate(result);
        }

        return error is null ? !dominant : error;
    }

    internal static bool? QuantifyBool<T>(IEnumerable<T> source, Func<T, bool?> predicate, bool dominant) {
        var sawNull = false;
        foreach (var item in source) {
            var result = predicate(item);
            if (result == dominant) {
                return dominant;
            }

            if (result is null) {
                sawNull = true;
            }
        }

        return sawNull ? null : !dominant;
    }

    public static object? ExistsOne(object? source, Func<object?, object?> predicate) {
        if (MacroSourceError(source) is { } sourceError) {
            return sourceError;
        }

        var count = 0;
        foreach (var item in Iterate(source)) {
            var result = predicate(item);
            if (result is CelError) {
                return result;
            }

            if (result is not (true or false)) {
                return Error("no matching overload");
            }

            if (result is true) {
                count++;
            }
        }

        return count == 1;
    }

    public static object? Filter(object? source, Func<object?, object?> predicate) {
        if (MacroSourceError(source) is { } sourceError) {
            return sourceError;
        }

        var result = new List<object?>();
        foreach (var item in Iterate(source)) {
            var include = predicate(item);
            if (include is CelError) {
                return include;
            }

            if (include is not (true or false)) {
                return Error("no matching overload");
            }

            if (include is true) {
                result.Add(item);
            }
        }

        return result;
    }

    public static object? MapMacro(object? source, Func<object?, object?> transform) {
        if (MacroSourceError(source) is { } sourceError) {
            return sourceError;
        }

        var result = new List<object?>();
        foreach (var item in Iterate(source)) {
            var transformed = transform(item);
            if (transformed is CelError) {
                return transformed;
            }

            result.Add(transformed);
        }

        return result;
    }

    public static object? MapMacro(object? source, Func<object?, object?> predicate, Func<object?, object?> transform) {
        if (MacroSourceError(source) is { } sourceError) {
            return sourceError;
        }

        var result = new List<object?>();
        foreach (var item in Iterate(source)) {
            var include = predicate(item);
            if (include is CelError) {
                return include;
            }

            if (include is not (true or false)) {
                return Error("no matching overload");
            }

            if (include is not true) {
                continue;
            }

            var transformed = transform(item);
            if (transformed is CelError) {
                return transformed;
            }

            result.Add(transformed);
        }

        return result;
    }

    public static object? Exists2(object? source, Func<object?, object?, object?> predicate) {
        return Scan2(source, (i, v) => predicate(i, v), "exists");
    }

    public static object? All2(object? source, Func<object?, object?, object?> predicate) {
        return Scan2(source, (i, v) => predicate(i, v), "all");
    }

    public static object? ExistsOne2(object? source, Func<object?, object?, object?> predicate) {
        if (MacroSourceError(source) is { } sourceError) {
            return sourceError;
        }

        var count = 0;
        foreach (var (key, value) in Iterate2(source)) {
            var result = predicate(key, value);
            if (result is CelError) {
                return result;
            }

            if (result is not (true or false)) {
                return Error("no matching overload");
            }

            if (result is true) {
                count++;
            }
        }

        return count == 1;
    }

    public static object? TransformList2(object? source, Func<object?, object?, object?> transform) {
        if (MacroSourceError(source) is { } sourceError) {
            return sourceError;
        }

        var result = new List<object?>();
        foreach (var (key, item) in Iterate2(source)) {
            var transformed = transform(key, item);
            if (transformed is CelError) {
                return transformed;
            }

            result.Add(transformed);
        }

        return result;
    }

    public static object? TransformList2(object? source, Func<object?, object?, object?> predicate, Func<object?, object?, object?> transform) {
        if (MacroSourceError(source) is { } sourceError) {
            return sourceError;
        }

        var result = new List<object?>();
        foreach (var (key, item) in Iterate2(source)) {
            var include = predicate(key, item);
            if (include is CelError) {
                return include;
            }

            if (include is not (true or false)) {
                return Error("no matching overload");
            }

            if (include is not true) {
                continue;
            }

            var transformed = transform(key, item);
            if (transformed is CelError) {
                return transformed;
            }

            result.Add(transformed);
        }

        return result;
    }

    public static object? TransformMap2(object? source, Func<object?, object?, object?> transform) {
        if (MacroSourceError(source) is { } sourceError) {
            return sourceError;
        }

        var result = new Dictionary<object, object?>(KeyComparer);
        foreach (var (key, value) in Iterate2(source)) {
            if (key is null) {
                return Error("invalid_argument");
            }

            var transformed = transform(key, value);
            if (transformed is CelError) {
                return transformed;
            }

            result[key] = transformed;
        }

        return result;
    }

    public static object? TransformMap2(object? source, Func<object?, object?, object?> predicate, Func<object?, object?, object?> transform) {
        if (MacroSourceError(source) is { } sourceError) {
            return sourceError;
        }

        var result = new Dictionary<object, object?>(KeyComparer);
        foreach (var (key, value) in Iterate2(source)) {
            if (key is null) {
                return Error("invalid_argument");
            }

            var include = predicate(key, value);
            if (include is CelError) {
                return include;
            }

            if (include is not (true or false)) {
                return Error("no matching overload");
            }

            if (include is not true) {
                continue;
            }

            var transformed = transform(key, value);
            if (transformed is CelError) {
                return transformed;
            }

            result[key] = transformed;
        }

        return result;
    }

    private static object? Scan2(object? source, Func<object?, object?, object?> predicate, string mode) {
        if (MacroSourceError(source) is { } sourceError) {
            return sourceError;
        }

        var error = (CelError?)null;
        foreach (var (key, value) in Iterate2(source)) {
            var result = predicate(key, value);
            if (mode == "exists" && result is true) {
                return true;
            }

            if (mode == "all" && result is false) {
                return false;
            }

            var failure = result as CelError ?? InvalidPredicate(result);
            if (failure is not null && error is null) {
                error = failure;
            }
        }

        return mode == "exists"
            ? error is null ? false : error
            : error is null ? true : error;
    }

    private static CelError? MacroSourceError(object? source) {
        return source switch {
            CelError error => error,
            IReadOnlyDictionary<object, object?> or IReadOnlyList<object?> or (IEnumerable and not string) => null,
            var _ => Error("no matching overload"),
        };
    }

    private static CelError? InvalidPredicate(object? result) {
        return result is true or false or CelError ? null : Error("no matching overload");
    }

    private static object? CompareResult(object? left, object? right, Func<int, bool> op) {
        if (FirstError(left, right) is { } error) {
            return error;
        }

        var comparison = Compare(left, right);
        return comparison.HasValue ? op(comparison.Value) : Error("no matching overload");
    }

    private static int? Compare(object? left, object? right) {
        if (TryCompareNumbers(left, right, out var numeric)) {
            return numeric;
        }

        return (left, right) switch {
            (string l, string r) => CompareStrings(l, r),
            (byte[] l, byte[] r) => CompareBytes(l, r),
            (bool l, bool r) => l.CompareTo(r),
            (CelTimestamp l, CelTimestamp r) => CompareComponents(l.Seconds, l.Nanos, r.Seconds, r.Nanos),
            (CelDuration l, CelDuration r) => CompareComponents(l.Seconds, l.Nanos, r.Seconds, r.Nanos),
            _ => null,
        };
    }

    internal static int CompareStrings(string left, string right) {
        using var leftRunes  = left.EnumerateRunes();
        using var rightRunes = right.EnumerateRunes();
        while (true) {
            var hasLeft  = leftRunes.MoveNext();
            var hasRight = rightRunes.MoveNext();
            if (hasLeft != hasRight) {
                return hasLeft ? 1 : -1;
            }

            if (!hasLeft) {
                return 0;
            }

            var comparison = leftRunes.Current.Value.CompareTo(rightRunes.Current.Value);
            if (comparison != 0) {
                return comparison;
            }
        }
    }

    private static bool EqualValue(object? left, object? right, bool mapKey = false) {
        HashSet<(object Left, object Right)>? path = null;
        return EqualValue(left, right, mapKey, ref path);
    }

    private static bool EqualValue(
        object? left, object? right, bool mapKey, ref HashSet<(object Left, object Right)>? path
    ) {
        if (mapKey && ReferenceEquals(left, right)) {
            return true;
        }

        if (left is null || right is null || DynamicValues.IsMissing(left) || DynamicValues.IsMissing(right)) {
            return ReferenceEquals(left, right);
        }

        var leftNumber = NormalizeScalar(left);
        var rightNumber = NormalizeScalar(right);
        if (!mapKey && (leftNumber is decimal || rightNumber is decimal)) {
            return (leftNumber, rightNumber) switch {
                (decimal l, decimal r) => l == r,
                (decimal l, long r)    => l == r,
                (decimal l, ulong r)   => l == r,
                (long l, decimal r)    => l == r,
                (ulong l, decimal r)   => l == r,
                _                      => false,
            };
        }

        if (IsNumber(leftNumber) && IsNumber(rightNumber)) {
            if (IsNaN(leftNumber) || IsNaN(rightNumber)) {
                return false;
            }

            if (TryCompareNumbers(leftNumber, rightNumber, out var numeric, mapKey)) {
                return numeric == 0;
            }
        }

        if (left is byte[] lb && right is byte[] rb) {
            return lb.SequenceEqual(rb);
        }

        if (left is not IEnumerable leftItems || right is not IEnumerable rightItems
         || left is string or byte[] || right is string or byte[]) {
            return left.GetType() == right.GetType() && left.Equals(right);
        }

        var pair = (left, right);
        var active = path ??= new(CollectionPairComparer);
        // The active frame still compares the elements after this back edge.
        if (!active.Add(pair)) {
            return true;
        }

        try {
            if (left is IReadOnlyList<object?> ll && right is IReadOnlyList<object?> rl) {
                var count = ll.Count;
                if (count != rl.Count) {
                    return false;
                }

                for (var i = 0; i < count; i++) {
                    if (!EqualValue(ll[i], rl[i], mapKey, ref path)) {
                        return false;
                    }
                }

                return true;
            }

            var leftEntries = MapEntries(left);
            var rightEntries = MapEntries(right);
            if (leftEntries is not null || rightEntries is not null) {
                return leftEntries is not null && rightEntries is not null && EqualMaps(leftEntries, rightEntries, mapKey, ref path);
            }

            return EqualSequences(leftItems, rightItems, mapKey, ref path);
        } finally {
            active.Remove(pair);
        }
    }

    private static bool EqualSequences(
        IEnumerable left, IEnumerable right, bool mapKey, ref HashSet<(object Left, object Right)>? path
    ) {
        if (left is ICollection leftCollection && right is ICollection rightCollection
         && leftCollection.Count != rightCollection.Count) {
            return false;
        }

        var leftEnumerator = left.GetEnumerator();
        try {
            var rightEnumerator = right.GetEnumerator();
            try {
                while (leftEnumerator.MoveNext()) {
                    if (!rightEnumerator.MoveNext() || !EqualValue(leftEnumerator.Current, rightEnumerator.Current, mapKey, ref path)) {
                        return false;
                    }
                }

                return !rightEnumerator.MoveNext();
            } finally {
                (rightEnumerator as IDisposable)?.Dispose();
            }
        } finally {
            (leftEnumerator as IDisposable)?.Dispose();
        }
    }

    private static bool EqualMaps(
        IEnumerable<KeyValuePair<object, object?>> left,
        IEnumerable<KeyValuePair<object, object?>> right,
        bool mapKey,
        ref HashSet<(object Left, object Right)>? path
    ) {
        var bothCanonical = left is Dictionary<object, object?> leftMap && ReferenceEquals(leftMap.Comparer, KeyComparer)
                         && right is Dictionary<object, object?> rightMap && ReferenceEquals(rightMap.Comparer, KeyComparer);
        Dictionary<object, object?> lookup;
        if (bothCanonical) {
            lookup = (Dictionary<object, object?>)right;
        } else {
            lookup = new(KeyComparer);
            foreach (var (key, value) in right) {
                if (!lookup.TryAdd(key, value)) {
                    return false;
                }
            }
        }

        // A CLR map's comparer may allow two keys that CEL considers equal.
        var remaining = lookup.Count;
        foreach (var (key, entry) in left) {
            if (--remaining < 0
             || !(bothCanonical ? lookup.TryGetValue(key, out var value) : lookup.Remove(key, out value))
             || !EqualValue(entry, value, mapKey, ref path)) {
                return false;
            }
        }

        return remaining == 0;
    }

    private static IEnumerable<KeyValuePair<object, object?>>? MapEntries(object value) {
        return value switch {
            IReadOnlyDictionary<object, object?> map => map,
            IDictionary map => ReadDictionary(map),
            IEnumerable when value is not string and not Array => MapAdapters.GetOrAdd(value.GetType(), static type => {
                var contract = type.GetInterfaces().FirstOrDefault(candidate =>
                    candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>));
                if (contract is null) return static _ => null;

                var adapter = typeof(CelValues).GetMethod(nameof(ReadMap), BindingFlags.Static | BindingFlags.NonPublic)
                           ?? throw new InvalidOperationException("Missing CEL map adapter.");
                return adapter.MakeGenericMethod(contract.GetGenericArguments())
                    .CreateDelegate<Func<object, IEnumerable<KeyValuePair<object, object?>>?>>();
            })(value),
            _ => null,
        };
    }

    private static IEnumerable<KeyValuePair<object, object?>> ReadDictionary(IDictionary map) {
        foreach (DictionaryEntry entry in map) {
            yield return new(entry.Key, entry.Value);
        }
    }

    private static IEnumerable<KeyValuePair<object, object?>> ReadMap<TKey, TValue>(object value) where TKey : notnull {
        foreach (var (key, entry) in (IReadOnlyDictionary<TKey, TValue>)value) {
            yield return new(key, entry);
        }
    }

    private static bool TryCompareNumbers(object? left, object? right, out int comparison, bool mapKey = false) {
        comparison = 0;
        if (!IsNumber(left) || !IsNumber(right)) {
            return false;
        }

        if (left is double ld && right is double rd) {
            comparison = ld.CompareTo(rd);
            return true;
        }

        if (left is double leftDouble && right is not null) {
            comparison = -CompareIntegerWithDouble(right, leftDouble, mapKey);
            return true;
        }

        if (right is double rightDouble && left is not null) {
            comparison = CompareIntegerWithDouble(left, rightDouble, mapKey);
            return true;
        }

        if (left is ulong lu && right is long rs) {
            comparison = rs < 0 ? 1 : lu.CompareTo((ulong)rs);
            return true;
        }

        if (left is long ls && right is ulong ru) {
            comparison = ls < 0 ? -1 : ((ulong)ls).CompareTo(ru);
            return true;
        }

        comparison = left switch {
            long l when right is long r => l.CompareTo(r),
            ulong l when right is ulong r => l.CompareTo(r),
            _ => 0,
        };
        return true;
    }

    private static int CompareIntegerWithDouble(object integer, double d, bool mapKey) {
        if (double.IsNaN(d) || double.IsPositiveInfinity(d)) {
            return -1;
        }

        if (double.IsNegativeInfinity(d)) {
            return 1;
        }

        // CEL compares mixed scalar numbers in the double domain; map lookup requires
        // lossless key conversion, as in cel-go's compare.go and map.go.
        if (!mapKey) {
            return integer switch {
                long l => d < (double)long.MinValue ? 1 : d > (double)long.MaxValue ? -1 : ((double)l).CompareTo(d),
                ulong u => d < 0 ? 1 : d > (double)ulong.MaxValue ? -1 : ((double)u).CompareTo(d),
                _ => 0,
            };
        }

        // A non-integral double is strictly below 2^53 in magnitude, so its floor orders it
        // exactly against any integer; an equal floor leaves the fraction to decide.
        if (d % 1 != 0) {
            var floor = (long)Math.Floor(d);
            if (integer is long l) {
                var c = l.CompareTo(floor);
                return c == 0 ? -1 : c;
            }

            if (floor < 0) {
                return 1;
            }

            var uc = ((ulong)integer).CompareTo((ulong)floor);
            return uc == 0 ? -1 : uc;
        }

        // Map-key conversion uses the same open Int64 endpoints as checked int(double).
        if (d > -9223372036854775808.0 && d < 9223372036854775808.0) {
            var li = (long)d;
            return integer switch {
                long l  => l.CompareTo(li),
                ulong u => li < 0 ? 1 : u.CompareTo((ulong)li),
                _       => 0,
            };
        }

        if (d >= 0) {
            return integer is ulong u && d < 18446744073709551616.0 ? u.CompareTo((ulong)d) : -1;
        }

        return 1;
    }

    private static object? TypeOf(object? value) {
        return value switch {
            null => new CelType("null_type"),
            bool => new CelType("bool"),
            long => new CelType("int"),
            ulong => new CelType("uint"),
            double => new CelType("double"),
            string => new CelType("string"),
            byte[] => new CelType("bytes"),
            IReadOnlyList<object?> => new CelType("list"),
            IReadOnlyDictionary<object, object?> => new CelType("map"),
            CelType => new CelType("type"),
            CelTimestamp => new CelType("google.protobuf.Timestamp"),
            CelDuration => new CelType("google.protobuf.Duration"),
            _ => new CelType("dyn"),
        };
    }

    private static object? ToInt(object? value) {
        try {
            return value switch {
                long i => i,
                ulong u when u <= long.MaxValue => (long)u,
                ulong => Error("range error"),
                double d when double.IsNaN(d) || double.IsInfinity(d) => Error("range error"),
                double d when d >= 9223372036854775808.0 || d <= -9223372036854775808.0 => Error("range error"),
                double d => (long)d,
                string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) => i,
                CelTimestamp ts => ts.Seconds,
                _ => Error("no matching overload"),
            };
        } catch (OverflowException) {
            return Error("range error");
        }
    }

    private static object? ToUInt(object? value) {
        try {
            return value switch {
                ulong u => u,
                long i when i >= 0 => (ulong)i,
                long => Error("range error"),
                double d when double.IsNaN(d) || double.IsInfinity(d) => Error("range error"),
                double d when d < 0 || d >= ulong.MaxValue => Error("range error"),
                double d => (ulong)d,
                string s when ulong.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u) => u,
                _ => Error("no matching overload"),
            };
        } catch (OverflowException) {
            return Error("range error");
        }
    }

    private static object? ToDouble(object? value) {
        return value switch {
            double d => d,
            long i => (double)i,
            ulong u => (double)u,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
            _ => Error("no matching overload"),
        };
    }

    private static object? ToStringValue(object? value) {
        return value switch {
            string s => s,
            long i => i.ToString(CultureInfo.InvariantCulture),
            ulong u => u.ToString(CultureInfo.InvariantCulture),
            double d => d.ToString("G15", CultureInfo.InvariantCulture),
            bool b => b ? "true" : "false",
            byte[] bytes => DecodeUtf8(bytes),
            CelType type => type.Name,
            CelTimestamp ts => FormatTimestamp(ts),
            CelDuration d => FormatDuration(d),
            _ => Error("no matching overload"),
        };
    }

    private static object? ToBytes(object? value) {
        return value switch {
            string s => Encoding.UTF8.GetBytes(s),
            byte[] bytes => bytes,
            _ => Error("no matching overload"),
        };
    }

    private static object? ToBool(object? value) {
        if (value is bool) {
            return value;
        }

        if (value is not string text) {
            return Error("no matching overload");
        }

        return text switch {
            "1" or "t" or "T" or "true" or "True" or "TRUE" => true,
            "0" or "f" or "F" or "false" or "False" or "FALSE" => false,
            var _ => Error("no matching overload"),
        };
    }

    private static object? ToTimestamp(object? value) {
        if (value is CelTimestamp) {
            return value;
        }

        if (value is long seconds) {
            return seconds is < -62_135_596_800L or > 253_402_300_799L ? Error("range") : new CelTimestamp(seconds, 0);
        }

        if (value is not string text) {
            return Error("no matching overload");
        }

        var normalized = Regex.Replace(text, "\\.[0-9]+", string.Empty);
        if (!DateTimeOffset.TryParse(normalized, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)) {
            return Error("invalid timestamp");
        }

        var nanos = ParseFractionNanos(text);
        var parsedSeconds = dto.ToUnixTimeSeconds();
        return new CelTimestamp(parsedSeconds, nanos);
    }

    private static object? ToDuration(object? value) {
        if (value is CelDuration) {
            return value;
        }

        if (value is not string text) {
            return Error("no matching overload");
        }

        return ParseDuration(text);
    }

    private static object? TimestampMember(object? target, string name, object?[]? args) {
        if (target is not CelTimestamp timestamp) {
            return Error("no matching overload");
        }

        var zone = args is { Length: 1 } ? args[0] as string : null;
        if (args is { Length: > 1 } || (args is { Length: 1 } && zone is null)) {
            return Error("no matching overload");
        }

        var local = ToLocalTime(timestamp, zone);
        if (local is not DateTimeOffset time) {
            return local;
        }

        return name switch {
            "getFullYear" => (long)time.Year,
            "getMonth" => (long)(time.Month - 1),
            "getDate" => (long)time.Day,
            "getDayOfMonth" => (long)(time.Day - 1),
            "getDayOfWeek" => (long)time.DayOfWeek,
            "getDayOfYear" => (long)(time.DayOfYear - 1),
            "getHours" => (long)time.Hour,
            "getMinutes" => (long)time.Minute,
            "getSeconds" => (long)time.Second,
            "getMilliseconds" => (long)(timestamp.Nanos / 1_000_000),
            _ => Error("no matching overload"),
        };
    }

    private static object? DurationMember(CelDuration duration, string name) {
        return name switch {
            "getHours" => duration.Seconds / 3600,
            "getMinutes" => duration.Seconds / 60,
            "getSeconds" => duration.Seconds,
            "getMilliseconds" => (long)(duration.Nanos / 1_000_000),
            _ => DynamicValues.Missing,
        };
    }

    private static object? ToLocalTime(CelTimestamp timestamp, string? zone) {
        DateTimeOffset dto;
        try {
            dto = DateTimeOffset.FromUnixTimeSeconds(timestamp.Seconds).AddTicks(timestamp.Nanos / 100);
        } catch (ArgumentOutOfRangeException) {
            return Error("range");
        }

        if (string.IsNullOrEmpty(zone) || zone is "UTC" or "Z") {
            return dto.ToUniversalTime();
        }

        if (TimeSpan.TryParse(zone.StartsWith("+", StringComparison.Ordinal) ? zone[1..] : zone, CultureInfo.InvariantCulture, out var offset)) {
            if (zone.StartsWith("-", StringComparison.Ordinal) && offset > TimeSpan.Zero) {
                offset = -offset;
            }

            // DateTimeOffset.ToOffset only accepts whole-minute offsets; reject finer offsets
            // here so callers observe the evaluator's error value, not an escaping exception.
            if (offset.Ticks % TimeSpan.TicksPerMinute != 0
             || offset < TimeSpan.FromHours(-14) || offset > TimeSpan.FromHours(14)) {
                return Error("invalid time zone");
            }

            return dto.ToOffset(offset);
        }

        try {
            return TimeZoneInfo.ConvertTime(dto, TimeZoneInfo.FindSystemTimeZoneById(zone));
        } catch (TimeZoneNotFoundException) {
            return Error("unknown time zone");
        } catch (InvalidTimeZoneException) {
            return Error("unknown time zone");
        }
    }

    private static IEnumerable<object?> Iterate(object? source) {
        return source switch {
            IReadOnlyDictionary<object, object?> map => map.Keys.Cast<object?>(),
            IReadOnlyList<object?> list => list,
            IEnumerable enumerable when source is not string => enumerable.Cast<object?>(),
            _ => [Error("no matching overload")],
        };
    }

    private static IEnumerable<(object? Key, object? Value)> Iterate2(object? source) {
        switch (source) {
            case IReadOnlyDictionary<object, object?> map:
                foreach (var pair in map) {
                    yield return (pair.Key, pair.Value);
                }

                break;
            case IReadOnlyList<object?> list:
                for (var i = 0; i < list.Count; i++) {
                    yield return ((long)i, list[i]);
                }

                break;
            default:
                yield return (0L, Error("no matching overload"));
                break;
        }
    }

    private static bool TryIndex(object? value, int count, out int index) {
        index = value switch {
            long i when i >= 0 && i < count => (int)i,
            ulong i when i < (ulong)count => (int)i,
            double d when d % 1 == 0 && d >= 0 && d < count => (int)d,
            _ => -1,
        };

        return index >= 0;
    }

    private static object? StringBinary(object? left, object? right, Func<string, string, bool> op) {
        if (FirstError(left, right) is { } error) {
            return error;
        }

        return left is string l && right is string r ? op(l, r) : Error("no matching overload");
    }

    private static CelError Error(string message) { return new(message); }

    private static bool IsError(object? value) { return value is CelError; }

    private static CelError? FirstError(object? left, object? right) {
        return left as CelError ?? right as CelError;
    }

    private static bool IsNumber(object? value) { return value is long or ulong or double; }

    private static bool IsNaN(object? value) { return value is double d && double.IsNaN(d); }

    private static int CompareBytes(byte[] left, byte[] right) {
        for (var i = 0; i < Math.Min(left.Length, right.Length); i++) {
            var comparison = left[i].CompareTo(right[i]);
            if (comparison != 0) {
                return comparison;
            }
        }

        return left.Length.CompareTo(right.Length);
    }

    private static IEnumerable<string> TextElements(string text) {
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext()) {
            yield return enumerator.GetTextElement();
        }
    }

    private static object? DecodeUtf8(byte[] bytes) {
        try {
            return new UTF8Encoding(false, true).GetString(bytes);
        } catch (DecoderFallbackException ex) {
            return Error(ex.Message);
        }
    }

    private static int CompareComponents(long leftSeconds, int leftNanos, long rightSeconds, int rightNanos) {
        var (ls, ln) = NormalizeComponents(leftSeconds, leftNanos);
        var (rs, rn) = NormalizeComponents(rightSeconds, rightNanos);
        var comparison = ls.CompareTo(rs);
        return comparison != 0 ? comparison : ln.CompareTo(rn);
    }

    private static object? AddDurations(CelDuration left, CelDuration right) {
        try {
            return DurationFromComponents(checked(left.Seconds + right.Seconds), (long)left.Nanos + right.Nanos);
        } catch (OverflowException) {
            return Error("overflow");
        }
    }

    private static object? SubtractDurations(CelDuration left, CelDuration right) {
        try {
            return DurationFromComponents(checked(left.Seconds - right.Seconds), (long)left.Nanos - right.Nanos);
        } catch (OverflowException) {
            return Error("overflow");
        }
    }

    private static object? SubtractTimestamps(CelTimestamp left, CelTimestamp right) {
        try {
            var (seconds, nanos) = NormalizeComponents(checked(left.Seconds - right.Seconds), (long)left.Nanos - right.Nanos);
            // Timestamp differences must remain representable as signed 64-bit nanoseconds.
            _ = checked(seconds * 1_000_000_000L + nanos);
            return new CelDuration(seconds, nanos);
        } catch (OverflowException) {
            return Error("range");
        }
    }

    private static object? DurationFromComponents(long seconds, long nanos) {
        var (total, rest) = NormalizeComponents(seconds, nanos);
        return total is < -315_576_000_000L or > 315_576_000_000L ? Error("range") : new CelDuration(total, rest);
    }

    // Canonical components keep |nanos| below one second with nanos sharing the sign of seconds.
    private static (long Seconds, int Nanos) NormalizeComponents(long seconds, long nanos) {
        var rest = nanos % 1_000_000_000L;
        var total = checked(seconds + (nanos - rest) / 1_000_000_000L);
        if (rest > 0 && total < 0) {
            total = checked(total + 1);
            rest -= 1_000_000_000L;
        } else if (rest < 0 && total > 0) {
            total = checked(total - 1);
            rest += 1_000_000_000L;
        }

        return (total, (int)rest);
    }

    private static object? AddDuration(CelTimestamp timestamp, CelDuration duration) {
        var seconds = checked(timestamp.Seconds + duration.Seconds);
        var nanos = timestamp.Nanos + duration.Nanos;
        if (nanos >= 1_000_000_000) {
            seconds = checked(seconds + 1);
            nanos -= 1_000_000_000;
        } else if (nanos < 0) {
            seconds = checked(seconds - 1);
            nanos += 1_000_000_000;
        }

        return seconds is < -62_135_596_800L or > 253_402_300_799L
            ? Error("range")
            : new CelTimestamp(seconds, nanos);
    }

    private static int ParseFractionNanos(string text) {
        var dot = text.IndexOf('.', StringComparison.Ordinal);
        if (dot < 0) {
            return 0;
        }

        var end = dot + 1;
        while (end < text.Length && char.IsDigit(text[end])) {
            end++;
        }

        var fraction = text.Substring(dot + 1, Math.Min(9, end - dot - 1)).PadRight(9, '0');
        return int.Parse(fraction, CultureInfo.InvariantCulture);
    }

    private static object? FormatTimestamp(CelTimestamp timestamp) {
        DateTimeOffset dto;
        try {
            dto = DateTimeOffset.FromUnixTimeSeconds(timestamp.Seconds).ToUniversalTime();
        } catch (ArgumentOutOfRangeException) {
            return Error("range");
        }

        return timestamp.Nanos == 0
            ? dto.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
            : dto.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)
            + "." + timestamp.Nanos.ToString("D9", CultureInfo.InvariantCulture).TrimEnd('0') + "Z";
    }

    private static string FormatDuration(CelDuration duration) {
        var (seconds, nanos) = NormalizeComponents(duration.Seconds, duration.Nanos);
        var sign = seconds < 0 || nanos < 0 ? "-" : string.Empty;
        var fraction = nanos == 0
            ? string.Empty
            : "." + Math.Abs(nanos).ToString("D9", CultureInfo.InvariantCulture).TrimEnd('0');
        return sign + Math.Abs(seconds).ToString(CultureInfo.InvariantCulture) + fraction + "s";
    }

    private static object? ParseDuration(string text) {
        var match = Regex.Match(text, "^(?<sign>-)?(?:(?<h>[0-9]+(?:\\.[0-9]+)?)h)?(?:(?<m>[0-9]+(?:\\.[0-9]+)?)m)?(?:(?<s>[0-9]+(?:\\.[0-9]+)?)s)?(?:(?<ms>[0-9]+(?:\\.[0-9]+)?)ms)?(?:(?<us>[0-9]+(?:\\.[0-9]+)?)us)?(?:(?<ns>[0-9]+)ns)?$");
        if (!match.Success || string.IsNullOrEmpty(match.Groups[0].Value.Replace("-", string.Empty, StringComparison.Ordinal))) {
            return Error("invalid duration");
        }

        try {
            decimal total = 0;
            if (match.Groups["h"].Success) {
                total += decimal.Parse(match.Groups["h"].Value, CultureInfo.InvariantCulture) * 3600;
            }

            if (match.Groups["m"].Success) {
                total += decimal.Parse(match.Groups["m"].Value, CultureInfo.InvariantCulture) * 60;
            }

            if (match.Groups["s"].Success) {
                total += decimal.Parse(match.Groups["s"].Value, CultureInfo.InvariantCulture);
            }

            if (match.Groups["ms"].Success) {
                total += decimal.Parse(match.Groups["ms"].Value, CultureInfo.InvariantCulture) / 1_000;
            }

            if (match.Groups["us"].Success) {
                total += decimal.Parse(match.Groups["us"].Value, CultureInfo.InvariantCulture) / 1_000_000;
            }

            if (match.Groups["ns"].Success) {
                total += decimal.Parse(match.Groups["ns"].Value, CultureInfo.InvariantCulture) / 1_000_000_000;
            }

            if (match.Groups["sign"].Success) {
                total = -total;
            }

            var seconds = decimal.Truncate(total);
            var nanos = (int)((total - seconds) * 1_000_000_000m);
            if (seconds is < -315_576_000_000m or > 315_576_000_000m) {
                return Error("range");
            }

            return new CelDuration((long)seconds, nanos);
        } catch (FormatException) {
            return Error("invalid duration");
        } catch (OverflowException) {
            return Error("range");
        }
    }

    // Losslessly equal numeric map keys share a hash; structural keys follow the same rule.
    private static int HashValue(object? value) {
        value = NormalizeScalar(value);
        switch (value) {
            case null:
                return 0;
            case byte[] bytes:
                return bytes.Aggregate(17, (hash, b) => hash * 31 + b);
            case double d:
                return HashDouble(d);
            case long i:
                return i.GetHashCode();
            case ulong u:
                return u <= long.MaxValue ? ((long)u).GetHashCode() : u.GetHashCode();
        }

        if (MapEntries(value) is { } map) {
            return map.Aggregate(17, (hash, pair) => hash ^ HashValue(pair.Key) * 397 ^ HashValue(pair.Value));
        }

        if (value is IEnumerable items && value is not string) {
            var hash = 17;
            foreach (var item in items) {
                hash = hash * 31 + HashValue(item);
            }

            return hash;
        }

        return value.GetHashCode();
    }

    private static int HashDouble(double d) {
        if (d % 1 != 0) {
            return d.GetHashCode();
        }

        if (d >= -9223372036854775808.0 && d < 9223372036854775808.0) {
            return ((long)d).GetHashCode();
        }

        if (d >= 0 && d < 18446744073709551616.0) {
            return ((ulong)d).GetHashCode();
        }

        return d.GetHashCode();
    }

    private sealed class CelKeyComparer : IEqualityComparer<object>
    {
        public new bool Equals(object? x, object? y) { return EqualValue(x, y, true); }

        public int GetHashCode(object obj) { return HashValue(obj); }
    }
}
