#nullable enable
using System;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq.Expressions;
using System.Reflection;

namespace Schemata.Expressions.Skeleton;

/// <summary>Checks scalar operations before a provider checks native translation.</summary>
public static class RelationalPredicate
{
    /// <summary>Checks a predicate for CLR operations with equivalent relational truth and error semantics.</summary>
    public static bool IsSafe(LambdaExpression predicate, LambdaExpression? projection = null, Func<MemberInfo, bool>? mapped = null) {
        var row = predicate.Parameters[0];
        return Predicate(predicate.Body);

        bool Predicate(Expression expression) => expression switch {
            BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.OrElse } logical =>
                Predicate(logical.Left) && Predicate(logical.Right),
            BinaryExpression binary => Comparison(binary),
            MethodCallExpression call => StringPattern(call),
            UnaryExpression { NodeType: ExpressionType.Not, Method: null } negated => Predicate(negated.Operand),
            ConstantExpression { Value: bool } => true,
            MemberExpression member => member.Type == typeof(bool) && IsSourceMember(member),
            _ => false,
        };

        bool StringPattern(MethodCallExpression call) =>
            call.Method.DeclaringType == typeof(string)
            && call.Method.Name is nameof(string.Contains) or nameof(string.StartsWith) or nameof(string.EndsWith)
            && call.Arguments.Count == 1
            && call.Object is { } target && Operand(target) is { Type: var targetType } && targetType == typeof(string)
            && call.Arguments[0] is ConstantExpression { Value: string };

        bool Comparison(BinaryExpression expression) {
            var equality = expression.NodeType is ExpressionType.Equal or ExpressionType.NotEqual;
            if (!equality && expression.NodeType is not (ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual
                or ExpressionType.LessThan or ExpressionType.LessThanOrEqual)) return false;

            var left = Operand(expression.Left);
            var right = Operand(expression.Right);
            if (left is null || right is null) return false;
            if (equality && (left is ConstantExpression { Value: null } || right is ConstantExpression { Value: null })) {
                return expression.Method is null || expression.Method.DeclaringType == typeof(string);
            }

            return expression.Method is null && IsIntegral(left.Type) && IsIntegral(right.Type)
                || equality && expression.Method is null && left.Type == typeof(bool) && right.Type == typeof(bool)
                || equality && IsStringEquality(expression, left, right)
                || equality && expression.Method is null && IsExactEquality(left.Type) && left.Type == right.Type;
        }

        Expression? Operand(Expression expression) => expression switch {
            ConstantExpression constant => constant,
            MemberExpression member when IsSourceMember(member) => member,
            UnaryExpression { NodeType: ExpressionType.Convert, Method: null } conversion
                when IsWidening(conversion.Operand.Type, conversion.Type) => Operand(conversion.Operand),
            _ => null,
        };

        bool IsSourceMember(MemberExpression member) {
            if (member.Expression != row) return false;
            if (projection is null || projection.Body == projection.Parameters[0]) {
                return IsNative(member.Member);
            }

            var source = projection.Parameters[0];
            if (projection.Body is MemberInitExpression init) {
                foreach (var binding in init.Bindings) {
                    if (binding is MemberAssignment assignment && assignment.Member == member.Member) {
                        return assignment.Expression is MemberExpression field && field.Expression == source && IsNative(field.Member);
                    }
                }
            }

            return false;
        }

        bool IsNative(MemberInfo member) => !member.IsDefined(typeof(NotMappedAttribute), true) && (mapped?.Invoke(member) ?? true);
    }

    private static bool IsStringEquality(BinaryExpression expression, Expression left, Expression right) =>
        left.Type == typeof(string) && right.Type == typeof(string)
        && (expression.Method is null
            || expression.Method.DeclaringType == typeof(string)
               && expression.Method.Name is "op_Equality" or "op_Inequality");

    private static bool IsExactEquality(Type type) =>
        type == typeof(Guid) || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(decimal) || type.IsEnum;

    private static bool IsIntegral(Type type) => !type.IsEnum && (Type.GetTypeCode(type) is TypeCode.SByte or TypeCode.Byte
        or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64);

    private static bool IsWidening(Type from, Type to) => IsIntegral(from)
        && (to == typeof(long) || (from == typeof(sbyte) || from == typeof(byte) || from == typeof(short)
                                || from == typeof(ushort)) && to == typeof(int));
}
