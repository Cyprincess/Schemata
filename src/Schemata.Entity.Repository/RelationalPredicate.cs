#nullable enable
using System;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Schemata.Entity.Repository;

/// <summary>Checks scalar expression semantics using storage evidence supplied by a repository.</summary>
public static class RelationalPredicate
{
    /// <summary>Storage evidence for an unconverted column, including ordinal text equality where available.</summary>
    public readonly record struct Column(bool CanBeNull, bool CompareValues, int Precision = 0, int Scale = 0,
        bool CompareOrdinalText = false);

    /// <summary>Returns a scalar predicate with CLR null semantics for native translation, or null when a node is unproved.</summary>
    public static Expression<Func<T, bool>>? Prepare<TEntity, T>(Expression<Func<T, bool>> predicate,
        Expression<Func<TEntity, T>>? projection, Func<MemberInfo, Column?> mapped) {
        if (projection is null && typeof(T) != typeof(TEntity)) return null;
        var row = predicate.Parameters[0];
        var body = PrepareNode(predicate.Body, false);
        return body is null ? null : predicate.Update(body, predicate.Parameters);

        Expression? PrepareNode(Expression node, bool negated) => node switch {
            BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.OrElse, Method: null } logical =>
                PrepareNode(logical.Left, negated) is { } left && PrepareNode(logical.Right, negated) is { } right
                    ? negated ? Expression.MakeBinary(Complement(logical.NodeType), left, right) : logical.Update(left, null, right)
                    : null,
            BinaryExpression comparison => PrepareComparison(comparison, negated),
            UnaryExpression { NodeType: ExpressionType.Not, Method: null } not => PrepareNode(not.Operand, !negated),
            ConstantExpression { Value: bool value } => negated ? Expression.Constant(!value) : node,
            MemberExpression member when member.Type == typeof(bool) && FindColumn(member) is { CompareValues: true } =>
                negated ? Expression.Not(member) : member,
            _ => null,
        };

        Expression? PrepareComparison(BinaryExpression node, bool negated) {
            var equality = node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual;
            if (!equality && node.NodeType is not (ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual
                or ExpressionType.LessThan or ExpressionType.LessThanOrEqual)) return null;
            if (node.Type != typeof(bool) || node.IsLiftedToNull || node.Left.Type != node.Right.Type) return null;
            var type = Underlying(node.Left.Type);
            if (node.IsLifted != (type != node.Left.Type) || !IsOperator(node, type, equality)) return null;
            if (!ReadOperand(node.Left, out var left, out var leftColumn) || !ReadOperand(node.Right, out var right, out var rightColumn)) return null;
            var nullTest = left is ConstantExpression { Value: null } || right is ConstantExpression { Value: null };
            if (nullTest) {
                return equality ? Compare() : null;
            }

            if (type == typeof(string)) {
                if (node.Method is null || leftColumn is null && rightColumn is null
                 || !IsOrdinalText(left, leftColumn) || !IsOrdinalText(right, rightColumn)) return null;
            } else if (leftColumn is { CompareValues: false } || rightColumn is { CompareValues: false }) {
                return null;
            }
            if (type == typeof(decimal) && !PreservesDecimal(left, right, leftColumn, rightColumn)) return null;

            var leftMissing = Missing(node.Left, left);
            var rightMissing = Missing(node.Right, right);
            var comparison = Compare();
            if (leftMissing is null && rightMissing is null) return comparison;

            // Give missing operands their own branches so SQL negation cannot turn a CLR match into UNKNOWN.
            Expression prepared = comparison;
            if (leftMissing is not null) prepared = Expression.AndAlso(Expression.Not(leftMissing), prepared);
            if (rightMissing is not null) prepared = Expression.AndAlso(Expression.Not(rightMissing), prepared);

            var missingMatch = (comparison.NodeType, leftMissing, rightMissing) switch {
                (ExpressionType.Equal, { } a, { } b) => Expression.AndAlso(a, b),
                (ExpressionType.NotEqual, { } a, { } b) =>
                    Expression.OrElse(Expression.AndAlso(a, Expression.Not(b)), Expression.AndAlso(Expression.Not(a), b)),
                (ExpressionType.NotEqual, _, _) => leftMissing ?? rightMissing,
                (_, { } a, { } b) when !equality && negated => Expression.OrElse(a, b),
                _ when !equality && negated => leftMissing ?? rightMissing,
                _ => null,
            };
            return missingMatch is null ? prepared : Expression.OrElse(missingMatch, prepared);

            BinaryExpression Compare() => negated
                ? Expression.MakeBinary(Complement(node.NodeType), node.Left, node.Right)
                : node;
        }

        bool ReadOperand(Expression operand, out Expression leaf, out Column? column) {
            leaf = operand;
            while (leaf is UnaryExpression { NodeType: ExpressionType.Convert, Method: null } convert
                && IsWidening(convert.Operand.Type, convert.Type)) {
                leaf = convert.Operand;
            }

            column = leaf is MemberExpression member ? FindColumn(member) : null;
            return leaf is ConstantExpression || column.HasValue;
        }

        Column? FindColumn(MemberExpression member) {
            if (member.Expression != row || !IsDirectMember(member.Member)
             || projection is not null && projection.Body != projection.Parameters[0] && IsOverridable(member.Member)) return null;
            var source = member;
            if (projection is not null && projection.Body != projection.Parameters[0]) {
                if (projection.Body is not MemberInitExpression init) return null;
                if (member.Member is PropertyInfo property
                 && (property.SetMethod is not { } setter || (setter.IsVirtual && !setter.IsFinal)
                     || !setter.IsDefined(typeof(CompilerGeneratedAttribute)))) return null;
                foreach (var binding in init.Bindings) {
                    if (binding.Member != member.Member) continue;
                    if (binding is not MemberAssignment { Expression: MemberExpression field }
                     || field.Expression != projection.Parameters[0] || !IsDirectMember(field.Member)) return null;
                    source = field;
                    break;
                }

                if (source == member) return null;
            }

            var column = mapped(source.Member);
            if (IsOverridable(source.Member) && column is not { CompareOrdinalText: true }) return null;
            return column is { CanBeNull: true } && source.Type.IsValueType && Underlying(source.Type) == source.Type ? null : column;
        }
    }

    private static BinaryExpression? Missing(Expression operand, Expression leaf) => leaf is not ConstantExpression
        && (leaf.Type == typeof(string) || Nullable.GetUnderlyingType(leaf.Type) is not null)
            ? Expression.Equal(operand, Expression.Constant(null, operand.Type)) : null;

    private static bool IsOrdinalText(Expression operand, Column? column) {
        if (column is { } mapped) return mapped.CompareOrdinalText;
        if (operand is not ConstantExpression { Value: string text }) return false;

        // SQLite's text parameter encoding replaces an unpaired UTF-16 surrogate.
        for (var i = 0; i < text.Length; i++) {
            if (!char.IsSurrogate(text[i])) continue;
            if (!char.IsSurrogatePair(text, i)) return false;
            i++;
        }

        return true;
    }

    private static ExpressionType Complement(ExpressionType type) => type switch {
        ExpressionType.AndAlso => ExpressionType.OrElse,
        ExpressionType.OrElse => ExpressionType.AndAlso,
        ExpressionType.Equal => ExpressionType.NotEqual,
        ExpressionType.NotEqual => ExpressionType.Equal,
        ExpressionType.GreaterThan => ExpressionType.LessThanOrEqual,
        ExpressionType.GreaterThanOrEqual => ExpressionType.LessThan,
        ExpressionType.LessThan => ExpressionType.GreaterThanOrEqual,
        ExpressionType.LessThanOrEqual => ExpressionType.GreaterThan,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    private static bool IsDirectMember(MemberInfo member) => member is FieldInfo || member is PropertyInfo {
        GetMethod: { } getter,
    } && getter.IsDefined(typeof(CompilerGeneratedAttribute));

    private static bool IsOverridable(MemberInfo member) => member is PropertyInfo { GetMethod: { IsVirtual: true, IsFinal: false } };

    private static Type Underlying(Type type) => Nullable.GetUnderlyingType(type) ?? type;

    private static bool IsOperator(BinaryExpression node, Type type, bool equality) {
        if (IsIntegral(type)) return node.Method is null;
        if (!equality) return false;
        if (type == typeof(bool) || type.IsEnum) return node.Method is null;
        if (type == typeof(string) && node.Method is null) return true;
        if (type != typeof(decimal) && type != typeof(Guid) && type != typeof(DateTime) && type != typeof(DateTimeOffset)
         && type != typeof(string)) return false;

        var name = node.NodeType == ExpressionType.Equal ? "op_Equality" : "op_Inequality";
        return node.Method is { IsStatic: true } method && method.DeclaringType == type && method.ReturnType == typeof(bool)
            && method.Name == name && method.GetParameters() is [var left, var right]
            && left.ParameterType == type && right.ParameterType == type;
    }

    private static bool PreservesDecimal(Expression left, Expression right, Column? leftColumn, Column? rightColumn) {
        if ((leftColumn ?? rightColumn) is not { Precision: var precision, Scale: var scale }) return true;
        if (precision is < 1 or > 28 || scale < 0 || scale > precision) return false;
        if (leftColumn.HasValue && rightColumn is { } other) return precision == other.Precision && scale == other.Scale;

        if ((leftColumn.HasValue ? right : left) is not ConstantExpression { Value: decimal value }
         || decimal.Round(value, scale) != value) return false;
        var limit = 1m;
        for (var i = scale; i < precision; i++) limit *= 10m;
        return value > -limit && value < limit;
    }

    /// <summary>Identifies integer CLR types that can widen to a signed 64-bit value without loss.</summary>
    public static bool IsIntegral(Type type) => !type.IsEnum && Type.GetTypeCode(type) is TypeCode.SByte or TypeCode.Byte
        or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64;

    private static bool IsWidening(Type from, Type to) {
        if (Nullable.GetUnderlyingType(from) is not null && Nullable.GetUnderlyingType(to) is null) return false;
        var source = Underlying(from);
        var target = Underlying(to);
        return (source == target && from != to) || IsIntegral(source) && (target == typeof(long)
            || target == typeof(int) && (source == typeof(sbyte) || source == typeof(byte)
                || source == typeof(short) || source == typeof(ushort)));
    }
}
