using System;
using System.Collections;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.RegularExpressions;
using Parlot;
using Schemata.Common;
using Schemata.Expressions.Cel.Expressions;
using Schemata.Expressions.Skeleton;

namespace Schemata.Expressions.Cel;

/// <summary>
///     Converts CEL AST nodes into LINQ expression tree nodes.
/// </summary>
internal sealed class CelCompileVisitor
{
    private static readonly MethodInfo ConcatMethod =
        typeof(string).GetMethod(nameof(string.Concat), [typeof(string), typeof(string)])
        ?? throw new InvalidOperationException("Missing string.Concat(string, string).");

    private static readonly MethodInfo CompareMethod =
        typeof(CelValues).GetMethod(nameof(CelValues.CompareStrings), BindingFlags.Static | BindingFlags.NonPublic,
            [typeof(string), typeof(string)])
        ?? throw new InvalidOperationException("Missing CEL code-point comparison helper.");

    private static readonly MethodInfo NormalizeMethod =
        typeof(CelValues).GetMethod(nameof(CelValues.Normalize), BindingFlags.Static | BindingFlags.NonPublic,
            [typeof(object)])
        ?? throw new InvalidOperationException("Missing CEL value normalization helper.");

    private static readonly MethodInfo ContainsMethod =
        typeof(string).GetMethod(nameof(string.Contains), [typeof(string)])
        ?? throw new InvalidOperationException("Missing string.Contains(string).");

    private static readonly MethodInfo StartsWithMethod =
        typeof(string).GetMethod(nameof(string.StartsWith), [typeof(string)])
        ?? throw new InvalidOperationException("Missing string.StartsWith(string).");

    private static readonly MethodInfo EndsWithMethod =
        typeof(string).GetMethod(nameof(string.EndsWith), [typeof(string)])
        ?? throw new InvalidOperationException("Missing string.EndsWith(string).");

    private static readonly MethodInfo StructuralEqualMethod =
        typeof(CelValues).GetMethod(nameof(CelValues.StructuralEqual), BindingFlags.Static | BindingFlags.NonPublic,
            [typeof(object), typeof(object)])
        ?? throw new InvalidOperationException("Missing CEL structural equality helper.");

    private static readonly MethodInfo RegexMatchMethod =
        typeof(CelCompileVisitor).GetMethod(nameof(IsRegexMatch), BindingFlags.Static | BindingFlags.NonPublic,
            [typeof(string), typeof(string)])
        ?? throw new InvalidOperationException("Missing CEL regular expression helper.");

    private static readonly MethodInfo StringSizeMethod =
        typeof(CelValues).GetMethod(nameof(CelValues.StringSize), BindingFlags.Static | BindingFlags.NonPublic,
            [typeof(string)])
        ?? throw new InvalidOperationException("Missing CEL string size helper.");

    private static readonly MethodInfo ListAddMethod =
        typeof(List<object?>).GetMethod(nameof(List<>.Add), [typeof(object)])
        ?? throw new InvalidOperationException("Missing List<object>.Add(object).");

    private static readonly MethodInfo DictionaryAddMethod =
        typeof(Dictionary<object, object?>).GetMethod(nameof(Dictionary<,>.Add), [typeof(object), typeof(object)])
        ?? throw new InvalidOperationException("Missing Dictionary<object, object>.Add(object, object).");

    private static readonly FrozenDictionary<(string Name, int Arity), MethodInfo> ValueMethods =
        typeof(CelValues).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
                         .ToFrozenDictionary(static method => (method.Name, method.GetParameters().Length));

    private readonly Stack<Dictionary<string, ParameterExpression>> _scopes = new();
    private readonly bool                                           _typedBindings;
    private readonly ExpressionCompileOptions?                      _options;

    /// <summary>
    ///     Creates a visitor for expressions evaluated against the supplied context type.
    /// </summary>
    public CelCompileVisitor(Type contextType, ExpressionCompileOptions? options, bool preserveErrors = false) {
        _typedBindings = !UsesValueSemantics(contextType);
        ValueMode = !_typedBindings || preserveErrors;
        _options  = options;
        Parameter = Expression.Parameter(contextType, LowerFirst(contextType.Name));
    }

    public bool ValueMode { get; }

    public bool RequiresValueSemantics { get; private set; }

    /// <summary>
    ///     Gets the root parameter used by generated expressions.
    /// </summary>
    public ParameterExpression Parameter { get; }

    /// <summary>
    ///     Visits a CEL AST node.
    /// </summary>
    public Expression Visit(CelNode node) {
        if (ValueMode && _typedBindings && TryBindTypedPath(node) is { } bound) {
            return ReferenceEquals(bound, Parameter) ? bound : Expression.Call(NormalizeMethod, ToObject(bound));
        }

        return node switch {
            CelConstant { ParsedBytes.IsDefault: false } constant =>
                CompileBytes(constant.ParsedBytes, ValueMode),
            CelConstant constant       => ValueMode ? ValueConstant(constant) : Expression.Constant(constant.Value),
            CelIdentifier identifier   => Visit(identifier),
            CelMember member           => ValueMode ? BuildValueMember(member) : Access(Visit(member.Target), member.Member),
            CelIndex index             => ValueMode ? ValueBinary(nameof(CelValues.Index), Visit(index.Target), Visit(index.Index)) : UnsupportedValueOnly("CEL indexing"),
            CelUnary unary             => BuildUnary(unary),
            CelBinary binary           => BuildBinary(binary),
            CelCall call               => BuildCall(call),
            CelMemberCall call         => ValueMode ? BuildValueMemberCall(call) : BuildMemberCall(call),
            CelConditional conditional => ValueMode ? BuildValueConditional(conditional) : BuildConditional(conditional),
            CelList list               => ValueMode ? BuildValueList(list) : BuildList(list),
            CelMap map                 => ValueMode ? BuildValueMap(map) : BuildMap(map),
            var _                      => throw new ParseException("Unsupported CEL node.", default),
        };
    }

    private Expression Visit(CelIdentifier node) {
        if (ValueMode) {
            foreach (var scope in _scopes) {
                if (scope.TryGetValue(node.Name, out var local)) {
                    return local;
                }
            }

            if (TryKnownType(node.Name, out var type)) {
                return Expression.Constant(type, typeof(object));
            }

            if (IsContextAlias(node.Name)) {
                return Parameter;
            }

            return Expression.Call(ValueMethod(nameof(CelValues.Identifier), 2), ToObject(Parameter),
                                   Expression.Constant(node.Name));
        }

        foreach (var scope in _scopes) {
            if (scope.TryGetValue(node.Name, out var local)) {
                return local;
            }
        }

        if (string.Equals(node.Name, Parameter.Name, StringComparison.Ordinal) || IsContextAlias(node.Name)) {
            return Parameter;
        }

        if (TryAccess(Parameter, node.Name, out var access)) {
            return access;
        }

        throw new ParseException($"undeclared reference to '{node.Name}' (in container '')", default);
    }

    private Expression BuildUnary(CelUnary node) {
        if (ValueMode) {
            var valueOperand = Visit(node.Operand);
            return node.Operator switch {
                "!"   => ValueUnary(nameof(CelValues.Not), valueOperand),
                "-"   => ValueUnary(nameof(CelValues.Negate), valueOperand),
                var _ => throw new ParseException($"Unsupported CEL unary operator '{node.Operator}'.", default),
            };
        }

        var operand = Visit(node.Operand);
        try {
            if (node.Operator == "-") {
                RequiresValueSemantics = true;
                return IsIntegral(operand.Type) ? Expression.NegateChecked(operand) : Expression.Negate(operand);
            }

            return node.Operator switch {
                "!"   => Expression.Not(ToBoolean(operand)),
                var _ => throw new ParseException($"Unsupported CEL unary operator '{node.Operator}'.", default),
            };
        } catch (Exception e) when (e is InvalidOperationException or ArgumentException) {
            throw new ParseException(e.Message, default);
        }
    }

    private Expression BuildBinary(CelBinary node) {
        if (ValueMode) {
            var valueLeft  = Visit(node.Left);
            var valueRight = Visit(node.Right);
            return node.Operator switch {
                "&&" => ValueBinary(nameof(CelValues.And), valueLeft, valueRight),
                "||" => ValueBinary(nameof(CelValues.Or), valueLeft, valueRight),
                "+"  => ValueBinary(nameof(CelValues.Add), valueLeft, valueRight),
                "-"  => ValueBinary(nameof(CelValues.Subtract), valueLeft, valueRight),
                "*"  => ValueBinary(nameof(CelValues.Multiply), valueLeft, valueRight),
                "/"  => ValueBinary(nameof(CelValues.Divide), valueLeft, valueRight),
                "%"  => ValueBinary(nameof(CelValues.Modulo), valueLeft, valueRight),
                "==" => ValueBinary(nameof(CelValues.Equal), valueLeft, valueRight),
                "!=" => ValueBinary(nameof(CelValues.NotEqual), valueLeft, valueRight),
                "<"  => ValueBinary(nameof(CelValues.Less), valueLeft, valueRight),
                "<=" => ValueBinary(nameof(CelValues.LessOrEqual), valueLeft, valueRight),
                ">"  => ValueBinary(nameof(CelValues.Greater), valueLeft, valueRight),
                ">=" => ValueBinary(nameof(CelValues.GreaterOrEqual), valueLeft, valueRight),
                "in" => ValueBinary(nameof(CelValues.Contains), valueRight, valueLeft),
                var _ => throw new ParseException($"Unsupported CEL binary operator '{node.Operator}'.", default),
            };
        }

        var left  = Visit(node.Left);
        var right = Visit(node.Right);

        // Binary numeric promotion picks the common non-narrowing representation before either
        // operand converts, so operand order cannot decide whether a wider value narrows
        // (int + long -> long, int + uint -> long, uint + ulong -> ulong, float -> double).
        if (TryNumericPromotion(left.Type, right.Type, out var commonType)) {
            left  = ConvertIfNeeded(left, commonType);
            right = ConvertIfNeeded(right, commonType);
        }

        if (IsNullConstant(left) || IsNullConstant(right)) {
            var comparison = TryBuildNullComparison(node.Operator, left, right);
            if (comparison is not null) {
                return comparison;
            }
        }

        try {
            if (node.Operator is "<" or "<=" or ">" or ">="
                && (Nullable.GetUnderlyingType(left.Type) is not null || Nullable.GetUnderlyingType(right.Type) is not null)) {
                RequiresValueSemantics = true;
            }

            return node.Operator switch {
                "&&" => Expression.AndAlso(ToBoolean(left), ToBoolean(right)),
                "||" => Expression.OrElse(ToBoolean(left), ToBoolean(right)),
                "+" when left.Type == typeof(string) && right.Type == typeof(string) =>
                    Expression.Call(ConcatMethod, left, right),
                "+" or "-" or "*" or "/" or "%" => BuildArithmetic(node.Operator, left, right),
                "==" or "!=" => BuildEquality(node.Operator, left, right),
                "<" or "<=" or ">" or ">=" when left.Type == typeof(string) && right.Type == typeof(string) =>
                    BuildStringRelation(node.Operator, left, right),
                "<" => Expression.LessThan(left, ConvertIfNeeded(right, left.Type)),
                "<=" => Expression.LessThanOrEqual(left, ConvertIfNeeded(right, left.Type)),
                ">" => Expression.GreaterThan(left, ConvertIfNeeded(right, left.Type)),
                ">=" => Expression.GreaterThanOrEqual(left, ConvertIfNeeded(right, left.Type)),
                "in" => BuildContains(right, left),
                var _ => throw new ParseException($"Unsupported CEL binary operator '{node.Operator}'.", default),
            };
        } catch (Exception e) when (e is InvalidOperationException or ArgumentException) {
            throw new ParseException(e.Message, default);
        }
    }

    private Expression BuildArithmetic(string op, Expression left, Expression right) {
        right = ConvertIfNeeded(right, left.Type);
        var integral = IsIntegral(left.Type);
        RequiresValueSemantics |= integral;
        return op switch {
            "+" when integral => Expression.AddChecked(left, right),
            "+"               => Expression.Add(left, right),
            "-" when integral => Expression.SubtractChecked(left, right),
            "-"               => Expression.Subtract(left, right),
            "*" when integral => Expression.MultiplyChecked(left, right),
            "*"               => Expression.Multiply(left, right),
            "/"               => Expression.Divide(left, right),
            "%"               => Expression.Modulo(left, right),
            var _             => throw new ParseException($"Unsupported CEL arithmetic operator '{op}'.", default),
        };
    }

    private static Expression BuildEquality(string op, Expression left, Expression right) {
        if (IsCollection(left.Type) && IsCollection(right.Type)) {
            var equal = Expression.Call(StructuralEqualMethod, ToObject(left), ToObject(right));
            return op == "!=" ? Expression.Not(equal) : equal;
        }

        right = ConvertIfNeeded(right, left.Type);
        return op == "!=" ? Expression.NotEqual(left, right) : Expression.Equal(left, right);
    }

    private Expression BuildStringRelation(string op, Expression left, Expression right) {
        RequiresValueSemantics = true;
        var comparison = Expression.Call(CompareMethod, left, right);
        var zero = Expression.Constant(0);
        return op switch {
            "<"  => Expression.LessThan(comparison, zero),
            "<=" => Expression.LessThanOrEqual(comparison, zero),
            ">"  => Expression.GreaterThan(comparison, zero),
            ">=" => Expression.GreaterThanOrEqual(comparison, zero),
            var _ => throw new ParseException($"Unsupported CEL string relation '{op}'.", default),
        };
    }

    private static bool IsIntegral(Type type) {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type == typeof(sbyte) || type == typeof(byte)
            || type == typeof(short) || type == typeof(ushort)
            || type == typeof(int) || type == typeof(uint)
            || type == typeof(long) || type == typeof(ulong);
    }

    private static bool IsCollection(Type type) {
        return type != typeof(string) && typeof(IEnumerable).IsAssignableFrom(type);
    }

    private Expression BuildCall(CelCall node) {
        if (ValueMode) {
            if (node is { Name: "has", Args.Count: 1 }) {
                return Expression.Call(ValueMethod(nameof(CelValues.Has), 1), ToObject(Visit(node.Args[0])));
            }

            if (node is { Name: "size", Args.Count: 1 }) {
                return ValueUnary(nameof(CelValues.Size), Visit(node.Args[0]));
            }

            if (node.Args.Count == 1 && IsConversion(node.Name)) {
                return Expression.Call(ValueMethod(nameof(CelValues.Convert), 2), Expression.Constant(node.Name),
                                       ToObject(Visit(node.Args[0])));
            }

            if (_options?.Functions.TryGetValue(node.Name, out var valueFunction) is true) {
                return valueFunction.Build(node.Args.Select(Visit).ToArray());
            }

            return Expression.Call(ValueMethod(nameof(CelValues.UnknownFunction), 1), Expression.Constant(node.Name));
        }

        if (node is { Name: "has", Args.Count: 1 }) {
            return BuildHas(node.Args[0]);
        }

        if (node is { Name: "size", Args.Count: 1 }) {
            return BuildSize(Visit(node.Args[0]));
        }

        // Unlike AIP's custom-first precedence, CEL matches structural has()/size() before custom
        // functions: those macros evaluate their arguments specially, so a custom binding must not
        // shadow them.
        if (_options?.Functions.TryGetValue(node.Name, out var function) is true) {
            return function.Build(node.Args.Select(Visit).ToArray());
        }

        throw new ParseException($"Unsupported CEL function '{node.Name}'.", default);
    }

    private Expression BuildMemberCall(CelMemberCall node) {
        var target = Visit(node.Target);
        if (node.Name is "exists" or "all" or "filter" or "map") {
            return BuildMacro(node.Name, target, node.Args);
        }

        return node.Name switch {
            "contains" when node.Args.Count == 1 => BuildContains(target, Visit(node.Args[0])),
            "startsWith" when node.Args.Count == 1 =>
                CallString(target, StartsWithMethod, Visit(node.Args[0])),
            "endsWith" when node.Args.Count == 1 => CallString(target, EndsWithMethod, Visit(node.Args[0])),
            "matches" when node.Args.Count == 1 => Expression.Call(RegexMatchMethod,
                ConvertIfNeeded(target, typeof(string)), ConvertIfNeeded(Visit(node.Args[0]), typeof(string))),
            "size" when node.Args.Count == 0 => BuildSize(target),
            var _ => throw new ParseException($"Unsupported CEL member function '{node.Name}'.", default),
        };
    }

    private Expression BuildConditional(CelConditional node) {
        var whenTrue  = Visit(node.WhenTrue);
        var whenFalse = Visit(node.WhenFalse);
        var type      = CommonType(whenTrue.Type, whenFalse.Type);
        return Expression.Condition(ToBoolean(Visit(node.Condition)), ConvertIfNeeded(whenTrue, type),
                                    ConvertIfNeeded(whenFalse, type));
    }

    private Expression BuildList(CelList node) {
        return Expression.ListInit(Expression.New(typeof(List<object?>)),
                                   node.Items.Select(item => Expression.ElementInit(
                                                         ListAddMethod, ConvertIfNeeded(Visit(item), typeof(object)))));
    }

    private Expression BuildMap(CelMap node) {
        return Expression.ListInit(Expression.New(typeof(Dictionary<object, object?>)),
                                   node.Entries.Select(entry => Expression.ElementInit(
                                                           DictionaryAddMethod, ConvertIfNeeded(Visit(entry.Key), typeof(object)),
                                                           ConvertIfNeeded(Visit(entry.Value), typeof(object)))));
    }

    private static Expression Access(Expression source, string name) {
        if (TryAccess(source, name, out var expression)) {
            return expression;
        }

        throw new ParseException($"Unknown member '{name}'.", default);
    }

    private Expression BuildMacro(string name, Expression source, IReadOnlyList<CelNode> args) {
        if (args is not [CelIdentifier identifier, _]) {
            throw new ParseException($"CEL macro '{name}' requires an iteration variable and expression.", default);
        }

        var elementType = GetElementType(source.Type);
        var parameter   = Expression.Parameter(elementType, identifier.Name);
        _scopes.Push(new() { [identifier.Name] = parameter });
        try {
            var body = Visit(args[1]);
            return name switch {
                "exists" => CallEnumerable(nameof(Enumerable.Any), elementType, source,
                                           Expression.Lambda(ToBoolean(body), parameter)),
                "all" => CallEnumerable(nameof(Enumerable.All), elementType, source,
                                        Expression.Lambda(ToBoolean(body), parameter)),
                "filter" => Expression.Call(typeof(Enumerable), nameof(Enumerable.ToList), [elementType],
                                            CallEnumerable(nameof(Enumerable.Where), elementType, source,
                                                           Expression.Lambda(ToBoolean(body), parameter))),
                "map" => BuildMapMacro(source, elementType, parameter, body),
                var _ => throw new ParseException($"Unsupported CEL macro '{name}'.", default),
            };
        } finally {
            _scopes.Pop();
        }
    }

    private static Expression BuildMapMacro(
        Expression          source,
        Type                elementType,
        ParameterExpression parameter,
        Expression          body
    ) {
        var selected = Expression.Call(typeof(Enumerable), nameof(Enumerable.Select), [elementType, body.Type],
                                       source, Expression.Lambda(body, parameter));
        return Expression.Call(typeof(Enumerable), nameof(Enumerable.ToList), [body.Type], selected);
    }

    private static Expression CallEnumerable(
        string           name,
        Type             elementType,
        Expression       source,
        LambdaExpression lambda
    ) {
        return Expression.Call(typeof(Enumerable), name, [elementType], source, lambda);
    }

    private static Expression BuildContains(Expression source, Expression value) {
        if (source.Type == typeof(string)) {
            return CallString(source, ContainsMethod, value);
        }

        if (TryGetDictionaryContainsKey(source.Type, out var containsKey, out var keyType)) {
            return Expression.Call(source, containsKey, ConvertIfNeeded(value, keyType));
        }

        var elementType = GetElementType(source.Type);
        return Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [elementType], source,
                               ConvertIfNeeded(value, elementType));
    }

    private static Expression BuildSize(Expression source) {
        if (source.Type == typeof(string)) {
            return Expression.Call(StringSizeMethod, source);
        }

        if (source.Type.IsArray) {
            return Expression.ArrayLength(source);
        }

        if (TryAccess(source, "Count", out var count)) {
            return count;
        }

        var elementType = GetElementType(source.Type);
        return Expression.Call(typeof(Enumerable), nameof(Enumerable.Count), [elementType], source);
    }

    private static Expression CallString(Expression source, MethodInfo method, Expression argument) {
        return Expression.Call(ConvertIfNeeded(source, typeof(string)), method,
                               ConvertIfNeeded(argument, typeof(string)));
    }

    private static Type GetElementType(Type type) {
        if (type.IsArray) {
            return type.GetElementType()!;
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>)) {
            return type.GetGenericArguments()[0];
        }

        foreach (var item in type.GetInterfaces()) {
            if (item.IsGenericType && item.GetGenericTypeDefinition() == typeof(IEnumerable<>)) {
                return item.GetGenericArguments()[0];
            }
        }

        throw new ParseException($"Type '{type}' is not enumerable.", default);
    }

    private static bool TryGetDictionaryKeyType(Type type, [NotNullWhen(true)] out Type? keyType) {
        if (type.IsGenericType) {
            var definition = type.GetGenericTypeDefinition();
            if (definition == typeof(Dictionary<,>)
             || definition == typeof(IDictionary<,>)
             || definition == typeof(IReadOnlyDictionary<,>)) {
                keyType = type.GetGenericArguments()[0];
                return true;
            }
        }

        foreach (var item in type.GetInterfaces()) {
            if (!item.IsGenericType) {
                continue;
            }

            var definition = item.GetGenericTypeDefinition();
            if (definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>)) {
                keyType = item.GetGenericArguments()[0];
                return true;
            }
        }

        keyType = null;
        return false;
    }

    private static bool TryGetDictionaryContainsKey(
        Type                                type,
        [NotNullWhen(true)] out MethodInfo? method,
        [NotNullWhen(true)] out Type?       keyType
    ) {
        method  = null;
        keyType = null;
        if (!TryGetDictionaryKeyType(type, out keyType)) {
            return false;
        }

        var direct = type.GetMethod("ContainsKey", [keyType]);
        if (direct is not null) {
            method = direct;
            return true;
        }

        foreach (var item in type.GetInterfaces()) {
            if (!item.IsGenericType) {
                continue;
            }

            var definition = item.GetGenericTypeDefinition();
            if (definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>)) {
                if (item.GetMethod("ContainsKey", [keyType]) is not { } interfaceMethod) {
                    continue;
                }

                method = interfaceMethod;
                return true;
            }
        }

        return false;
    }

    private static Type CommonType(Type left, Type right) {
        if (left == right) {
            return left;
        }

        if (left.IsAssignableFrom(right)) {
            return left;
        }

        if (right.IsAssignableFrom(left)) {
            return right;
        }

        return typeof(object);
    }

    private static bool TryNumericPromotion(Type left, Type right, [NotNullWhen(true)] out Type? common) {
        var leftValue  = Nullable.GetUnderlyingType(left) ?? left;
        var rightValue = Nullable.GetUnderlyingType(right) ?? right;
        if (!IsNumeric(leftValue) || !IsNumeric(rightValue)) {
            common = null;
            return false;
        }

        var promoted = BinaryNumericType(leftValue, rightValue)
            ?? throw new ParseException($"No common numeric type for '{left}' and '{right}'.", default);

        common = left != leftValue || right != rightValue
            ? typeof(Nullable<>).MakeGenericType(promoted)
            : promoted;
        return true;
    }

    private static bool IsNumeric(Type type) {
        return type == typeof(sbyte) || type == typeof(byte)
            || type == typeof(short) || type == typeof(ushort)
            || type == typeof(int) || type == typeof(uint)
            || type == typeof(long) || type == typeof(ulong)
            || type == typeof(float) || type == typeof(double);
    }

    // C# binary numeric promotion over CEL's numeric representations: floating operands widen to
    // double, otherwise the predefined operator sets decide (uint with a signed 32-bit or smaller
    // operand widens to long; ulong pairs only with unsigned operands; signed long has no common
    // representation with ulong).
    private static Type? BinaryNumericType(Type left, Type right) {
        if (left == typeof(double) || left == typeof(float) || right == typeof(double) || right == typeof(float)) {
            return typeof(double);
        }

        if (left == typeof(ulong) || right == typeof(ulong)) {
            return IsSigned(left) || IsSigned(right) ? null : typeof(ulong);
        }

        if (left == typeof(long) || right == typeof(long)) {
            return typeof(long);
        }

        if (left == typeof(uint) || right == typeof(uint)) {
            return IsSigned(left) || IsSigned(right) ? typeof(long) : typeof(uint);
        }

        return typeof(int);
    }

    private static bool IsSigned(Type type) {
        return type == typeof(sbyte) || type == typeof(short) || type == typeof(int) || type == typeof(long);
    }

    private bool IsContextAlias(string name) {
        return _options?.ContextAlias is { } alias && string.Equals(name, alias, StringComparison.Ordinal);
    }

    private static bool TryAccess(Expression source, string name, [NotNullWhen(true)] out Expression? expression) {
        expression = MemberAccess.Resolve(source, name);
        return expression is not null;
    }

    private Expression BuildHas(CelNode node) {
        if (node is CelMember member) {
            var receiver = Visit(member.Target);
            if (TryGetDictionaryContainsKey(receiver.Type, out var containsKey, out var keyType)
             && keyType == typeof(string)) {
                return Expression.Call(receiver, containsKey, Expression.Constant(member.Member, typeof(string)));
            }

            if (!TryAccess(receiver, member.Member, out var access)) {
                return Expression.Constant(false);
            }

            var present = Has(access);
            return receiver.Type.IsValueType && Nullable.GetUnderlyingType(receiver.Type) is null
                ? present
                : Expression.AndAlso(Expression.NotEqual(receiver, Expression.Constant(null, receiver.Type)), present);
        }

        if (node is CelIdentifier identifier) {
            foreach (var scope in _scopes) {
                if (scope.ContainsKey(identifier.Name)) {
                    return Expression.Constant(true);
                }
            }

            if (!string.Equals(identifier.Name, Parameter.Name, StringComparison.Ordinal)
             && !IsContextAlias(identifier.Name)
             && !TryAccess(Parameter, identifier.Name, out _)) {
                throw new ParseException($"Undeclared identifier '{identifier.Name}' in has() macro.", default);
            }
        }

        return Has(Visit(node));
    }

    private static Expression Has(Expression expression) {
        if (expression.Type.IsValueType && Nullable.GetUnderlyingType(expression.Type) is null) {
            return Expression.Constant(true);
        }

        return Expression.NotEqual(expression, Expression.Constant(null, expression.Type));
    }

    private static Expression ConvertIfNeeded(Expression expression, Type type) {
        return expression.Type == type ? expression : Expression.Convert(expression, type);
    }

    private static bool IsNullConstant(Expression expression) {
        return expression is ConstantExpression { Value: null };
    }

    // Heterogeneous equality decides null comparisons by type agreement and never unwraps the
    // null constant; ordering has no null binding at all.
    private static Expression? TryBuildNullComparison(string op, Expression left, Expression right) {
        switch (op) {
            case "==" or "!=":
                var other = IsNullConstant(left) ? right : left;
                if (other.Type.IsValueType && Nullable.GetUnderlyingType(other.Type) is null) {
                    // A non-nullable value operand has a different type than null, so the
                    // comparison is decided statically.
                    return Expression.Constant(op == "!=");
                }

                return null;
            case "<" or "<=" or ">" or ">=":
                throw new ParseException($"Operator '{op}' has no binding for null.", default);
            default:
                return null;
        }
    }

    private static Expression ToBoolean(Expression expression) {
        if (expression.Type == typeof(bool)) {
            return expression;
        }

        if (expression.Type == typeof(bool?)) {
            return Expression.Equal(expression, Expression.Constant(true, typeof(bool?)));
        }

        if (expression is ConstantExpression { Value: null }) {
            return Expression.Constant(false);
        }

        throw new ParseException($"Expression of type '{expression.Type}' cannot be used as a boolean.", default);
    }

    private static bool UsesValueSemantics(Type contextType) {
        return contextType == typeof(object)
            || typeof(IReadOnlyDictionary<string, object?>).IsAssignableFrom(contextType)
            || typeof(IDictionary<string, object?>).IsAssignableFrom(contextType)
            || typeof(IDictionary).IsAssignableFrom(contextType);
    }

    private static bool IsConversion(string name) {
        return name is "int" or "uint" or "double" or "string" or "bytes" or "bool" or "timestamp" or "duration" or "dyn" or "type";
    }

    private static Expression CompileBytes(ImmutableArray<byte> bytes, bool valueMode) {
        var copy = Expression.Call(typeof(CelCompileVisitor), nameof(CopyBytes), null, Expression.Constant(bytes));
        return valueMode ? Expression.Convert(copy, typeof(object)) : copy;
    }

    private static byte[] CopyBytes(ImmutableArray<byte> bytes) => bytes.AsSpan().ToArray();

    private static Expression ValueConstant(CelConstant value) {
        var constant = value.Value switch {
            int i        => (long)i,
            var other    => other,
        };

        return Expression.Constant(constant, typeof(object));
    }

    private static Expression ValueMember(Expression container, string name) {
        return Expression.Call(ValueMethod(nameof(CelValues.Member), 2), ToObject(container), Expression.Constant(name));
    }

    private Expression? TryBindTypedPath(CelNode node) {
        switch (node) {
            case CelIdentifier identifier when !_scopes.Any(scope => scope.ContainsKey(identifier.Name)):
                if (identifier.Name == Parameter.Name || IsContextAlias(identifier.Name)) return Parameter;
                return TryAccess(Parameter, identifier.Name, out var access) ? access : null;
            case CelMember member when TryBindTypedPath(member.Target) is { } receiver:
                return TryAccess(receiver, member.Member, out var property) ? property : null;
            default:
                return null;
        }
    }

    private Expression BuildValueMember(CelMember member) {
        if (TryQualifiedType(member, out var type)) {
            return Expression.Constant(type, typeof(object));
        }

        if (member.Target is CelIdentifier identifier && !_scopes.Any(scope => scope.ContainsKey(identifier.Name))) {
            if (IsContextAlias(identifier.Name)) {
                return ValueMember(Parameter, member.Member);
            }

            return Expression.Call(ValueMethod(nameof(CelValues.QualifiedMember), 3), ToObject(Parameter),
                Expression.Constant(identifier.Name), Expression.Constant(member.Member));
        }
        return ValueMember(Visit(member.Target), member.Member);
    }

    private static bool TryKnownType(string name, out CelType type) {
        type = name switch {
            "bool"      => new("bool"),
            "int"       => new("int"),
            "uint"      => new("uint"),
            "double"    => new("double"),
            "string"    => new("string"),
            "bytes"     => new("bytes"),
            "list"      => new("list"),
            "map"       => new("map"),
            "type"      => new("type"),
            "null_type" => new("null_type"),
            var _       => default,
        };
        return !string.IsNullOrEmpty(type.Name);
    }

    private static bool TryQualifiedType(CelNode node, out CelType type) {
        var parts = new Stack<string>();
        var current = node;
        while (current is CelMember member) {
            parts.Push(member.Member);
            current = member.Target;
        }

        if (current is CelIdentifier identifier) {
            parts.Push(identifier.Name);
        }

        var name = string.Join('.', parts);
        type = name switch {
            "google.protobuf.Timestamp" => new("google.protobuf.Timestamp"),
            "google.protobuf.Duration"  => new("google.protobuf.Duration"),
            var _                       => default,
        };
        return !string.IsNullOrEmpty(type.Name);
    }

    private static Expression ValueUnary(string method, Expression operand) {
        return Expression.Call(ValueMethod(method, 1), ToObject(operand));
    }

    private static Expression ValueBinary(string method, Expression left, Expression right) {
        return Expression.Call(ValueMethod(method, 2), ToObject(left), ToObject(right));
    }

    private Expression BuildValueConditional(CelConditional node) {
        var condition = Expression.Variable(typeof(object), "condition");
        var assign    = Expression.Assign(condition, ToObject(Visit(node.Condition)));
        var whenTrue  = ToObject(Visit(node.WhenTrue));
        var whenFalse = ToObject(Visit(node.WhenFalse));
        return Expression.Block(
            [condition],
            assign,
            Expression.Condition(
                Expression.Call(ValueMethod(nameof(CelValues.IsTrue), 1), condition),
                whenTrue,
                Expression.Condition(
                    Expression.Call(ValueMethod(nameof(CelValues.IsFalse), 1), condition),
                    whenFalse,
                    Expression.Call(ValueMethod(nameof(CelValues.ConditionalError), 1), condition))));
    }

    private Expression BuildValueList(CelList node) {
        return Expression.Call(ValueMethod(nameof(CelValues.List), 1),
                               Expression.NewArrayInit(typeof(object), node.Items.Select(item => ToObject(Visit(item)))));
    }

    private Expression BuildValueMap(CelMap node) {
        return Expression.Call(ValueMethod(nameof(CelValues.Map), 1),
                               Expression.NewArrayInit(typeof(object), node.Entries.SelectMany(entry => new[] {
                                   ToObject(Visit(entry.Key)), ToObject(Visit(entry.Value)),
                               })));
    }

    private Expression BuildValueMemberCall(CelMemberCall node) {
        var target = Visit(node.Target);
        if (node.Name is "exists" or "all" or "exists_one" or "existsOne" or "filter" or "map" or "transformList" or "transformMap") {
            return BuildValueMacro(node.Name, target, node.Args);
        }

        var args = node.Args.Select(arg => ToObject(Visit(arg))).ToArray();
        return Expression.Call(ValueMethod(nameof(CelValues.Call), 3),
                               Expression.Constant(node.Name),
                               ToObject(target),
                               Expression.NewArrayInit(typeof(object), args));
    }

    private Expression BuildValueMacro(string name, Expression source, IReadOnlyList<CelNode> args) {
        if (args.Count < 2 || args[0] is not CelIdentifier first) {
            throw new ParseException($"CEL macro '{name}' requires iteration variables and expression.", default);
        }

        // Macros dispatch by name and arity before shape matching: a three-argument map is a
        // filtered map even when its predicate is a bare identifier, which shape-matching would
        // misread as a two-variable macro signature.
        if (name == "map" && args.Count == 3) {
            var filterParameter = Expression.Parameter(typeof(object), first.Name);
            _scopes.Push(new() { [first.Name] = filterParameter });
            try {
                var predicate = Expression.Lambda<Func<object?, object?>>(ToObject(Visit(args[1])), filterParameter);
                var transform = Expression.Lambda<Func<object?, object?>>(ToObject(Visit(args[2])), filterParameter);
                return Expression.Call(ValueMethod(nameof(CelValues.MapMacro), 3), ToObject(source), predicate,
                                       transform);
            } finally {
                _scopes.Pop();
            }
        }

        if (args is [_, CelIdentifier second, _, ..]) {
            return BuildValueMacro2(name, source, first.Name, second.Name, args.Skip(2).ToArray());
        }

        var parameter = Expression.Parameter(typeof(object), first.Name);
        _scopes.Push(new() { [first.Name] = parameter });
        try {
            if (args.Count != 2) {
                throw new ParseException($"CEL macro '{name}' has an unsupported argument shape.", default);
            }

            var body = Expression.Lambda<Func<object?, object?>>(ToObject(Visit(args[1])), parameter);
            var method = name switch {
                "exists" => nameof(CelValues.Exists),
                "all" => nameof(CelValues.All),
                "exists_one" or "existsOne" => nameof(CelValues.ExistsOne),
                "filter" => nameof(CelValues.Filter),
                "map" => nameof(CelValues.MapMacro),
                var _ => throw new ParseException($"Unsupported CEL macro '{name}'.", default),
            };
            return Expression.Call(ValueMethod(method, 2), ToObject(source), body);
        } finally {
            _scopes.Pop();
        }
    }

    private Expression BuildValueMacro2(string name, Expression source, string first, string second, IReadOnlyList<CelNode> rest) {
        var index = Expression.Parameter(typeof(object), first);
        var value = Expression.Parameter(typeof(object), second);
        _scopes.Push(new() { [first] = index, [second] = value });
        try {
            if (name is "transformList" or "transformMap" && rest.Count == 2) {
                var predicate = Expression.Lambda<Func<object?, object?, object?>>(ToObject(Visit(rest[0])), index, value);
                var transform = Expression.Lambda<Func<object?, object?, object?>>(ToObject(Visit(rest[1])), index, value);
                var filterMethod = name == "transformMap" ? nameof(CelValues.TransformMap2) : nameof(CelValues.TransformList2);
                return Expression.Call(ValueMethod(filterMethod, 3), ToObject(source), predicate, transform);
            }

            if (rest.Count != 1) {
                throw new ParseException($"CEL macro '{name}' has an unsupported argument shape.", default);
            }

            var body = Expression.Lambda<Func<object?, object?, object?>>(ToObject(Visit(rest[0])), index, value);
            var method = name switch {
                "exists" => nameof(CelValues.Exists2),
                "all" => nameof(CelValues.All2),
                "exists_one" or "existsOne" => nameof(CelValues.ExistsOne2),
                "transformList" => nameof(CelValues.TransformList2),
                "transformMap" => nameof(CelValues.TransformMap2),
                var _ => throw new ParseException($"Unsupported CEL macro '{name}'.", default),
            };
            return Expression.Call(ValueMethod(method, 2), ToObject(source), body);
        } finally {
            _scopes.Pop();
        }
    }

    private static bool IsRegexMatch(string input, string pattern) {
        return Regex.IsMatch(input, pattern, RegexOptions.None, TimeSpan.FromMilliseconds(100));
    }

    private static MethodInfo ValueMethod(string name, int parameterCount) {
        return ValueMethods.GetValueOrDefault((name, parameterCount))
            ?? throw new InvalidOperationException($"Missing CEL value method '{name}' with {parameterCount} parameters.");
    }

    private static Expression ToObject(Expression expression) {
        return expression.Type == typeof(object) ? expression : Expression.Convert(expression, typeof(object));
    }

    private static Expression UnsupportedValueOnly(string construct) {
        throw new ParseException($"{construct} are not supported in typed evaluation.", default);
    }

    private static string LowerFirst(string name) {
        return name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name[1..];
    }

}
