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

    private static readonly ConstructorInfo MapConstructor =
        typeof(Dictionary<object, object?>).GetConstructor([typeof(int), typeof(IEqualityComparer<object>)])
        ?? throw new InvalidOperationException("Missing CEL map constructor.");

    private static readonly FrozenDictionary<(string Name, int Arity), MethodInfo> ValueMethods =
        typeof(CelValues).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
                         .ToFrozenDictionary(static method => (method.Name, method.GetParameters().Length));

    private static readonly ConstructorInfo EvaluationErrorConstructor =
        typeof(EvaluationError).GetConstructor([typeof(CelError)])
        ?? throw new InvalidOperationException("Missing CEL evaluation error constructor.");

    private readonly Stack<Dictionary<string, ParameterExpression>>           _scopes     = new();
    private readonly Stack<List<(ParameterExpression Variable, Expression Value)>?> _nullGuards = new();
    private readonly bool                                                     _valueMode;
    private readonly bool                                                     _captureErrors;
    private readonly Type                                                     _resultType;
    private readonly ExpressionCompileOptions?                                _options;
    private          HashSet<ListInitExpression>?                             _listLiterals;
    private          int                                                      _errorSites;

    private bool UseNullGuards => !_valueMode && _resultType == typeof(bool) && _nullGuards.Count > 0 && _nullGuards.Peek() is not null;

    public CelCompileVisitor(Type contextType, Type resultType, ExpressionCompileOptions? options) {
        _valueMode     = UsesValueSemantics(contextType);
        _captureErrors = !_valueMode && (resultType == typeof(bool) || resultType == typeof(object));
        _resultType    = resultType;
        _options       = options;
        Parameter      = Expression.Parameter(contextType, LowerFirst(contextType.Name));
    }

    public ParameterExpression Parameter { get; }

    public Expression Bind(CelNode node) {
        if (!_valueMode && _resultType == typeof(bool)) {
            var guards = new List<(ParameterExpression, Expression)>();
            _nullGuards.Push(guards);
            Expression body;
            try {
                body = Visit(node);
                if (body.Type == typeof(bool?)) {
                    body = Expression.Equal(body, Expression.Constant(true, typeof(bool?)));
                } else if (body.Type != typeof(bool)) {
                    body = ToBoolean(body);
                    if (body.Type == typeof(bool?)) {
                        body = Expression.Equal(body, Expression.Constant(true, typeof(bool?)));
                    }
                }
            } finally {
                _nullGuards.Pop();
            }

            if (guards.Count > 0) {
                body = FoldNullGuards(body, guards, Expression.Constant(false));
            }

            return _errorSites == 0 ? body : Expression.TryCatch(body,
                Expression.Catch(typeof(EvaluationError), Expression.Constant(false)));
        }

        var resultBody = Visit(node);
        if (_resultType == typeof(bool)) {
            resultBody = Expression.Call(ValueMethod(nameof(CelValues.IsTrue), 1), ToObject(resultBody));
            return _errorSites == 0 ? resultBody : Expression.TryCatch(resultBody,
                Expression.Catch(typeof(EvaluationError), Expression.Constant(false)));
        }

        var result = _valueMode ? ConvertIfNeeded(resultBody, _resultType) : Project(resultBody, _resultType);
        return _errorSites == 0 ? result : CaptureError(result);
    }

    private Expression Project(Expression source, Type target, bool elementProjection = false, bool sequenceView = false) {
        if (target.IsAssignableFrom(source.Type) || Nullable.GetUnderlyingType(target) == source.Type) {
            return ConvertIfNeeded(source, target);
        }

        if (IsNullConstant(source) && (!target.IsValueType || Nullable.GetUnderlyingType(target) is not null)) {
            return Expression.Constant(null, target);
        }

        if (elementProjection && IsLosslessNumericConversion(source.Type, target)) {
            return ConvertIfNeeded(source, target);
        }

        if (FindListElementType(target) is { } element && target.IsAssignableFrom(typeof(List<>).MakeGenericType(element))) {
            if (source is ConditionalExpression conditional) {
                return Expression.Condition(conditional.Test, Project(conditional.IfTrue, target, elementProjection, sequenceView),
                                            Project(conditional.IfFalse, target, elementProjection, sequenceView));
            }

            // A conditional's sequence view is for CEL consumers of the joined type. A typed
            // result can project the original branch before its element type is erased.
            if (source is MethodCallExpression view && view.Method.DeclaringType == typeof(CelCompileVisitor)
             && view.Method.Name == nameof(ProjectSequence)) {
                return Project(view.Arguments[0], target, elementProjection, sequenceView);
            }

            if (source is UnaryExpression { NodeType: ExpressionType.Convert, Method: null } conversion
             && source.Type.IsAssignableFrom(conversion.Operand.Type)) {
                return Project(conversion.Operand, target, elementProjection, sequenceView);
            }

            if (!sequenceView && source is ListInitExpression literal && _listLiterals?.Contains(literal) == true) {
                var items = literal.Initializers.Select(init => Project(Unbox(init.Arguments[0]), element, true));
                return ConvertIfNeeded(BuildList(element, items), target);
            }

            if (!sequenceView && source is MethodCallExpression map && map.Method.DeclaringType == typeof(CelCompileVisitor)
             && map.Method.Name == nameof(MapToList) && map.Arguments[1] is LambdaExpression selector) {
                var item = selector.Parameters[0];
                var list = BuildMapMacro(map.Arguments[0], item.Type, item, Project(selector.Body, element, true));
                return ConvertIfNeeded(list, target);
            }

            if (FindListElementType(source.Type) is { } sourceElement) {
                var item = Expression.Parameter(sourceElement, "item");
                var project = Expression.Lambda(Project(item, element, true, sequenceView), item);
                var list = Expression.Call(typeof(CelCompileVisitor), sequenceView ? nameof(ProjectSequence) : nameof(ProjectList),
                    [sourceElement, element], source, project);
                return ConvertIfNeeded(list, target);
            }

            throw new ParseException($"Cannot project '{source.Type}' to '{target}'.", default);
        }

        return elementProjection
            ? throw new ParseException($"Cannot project list element '{source.Type}' to '{target}'.", default)
            : ConvertIfNeeded(source, target);

        static Expression Unbox(Expression value) =>
            value is UnaryExpression { NodeType: ExpressionType.Convert, Method: null, Type: var type, Operand: var operand }
                && type == typeof(object) ? operand : value;
    }

    private static IEnumerable<TResult>? ProjectSequence<TSource, TResult>(IEnumerable<TSource>? source, Func<TSource, TResult> project) =>
        source?.Select(project);

    private static List<TResult>? ProjectList<TSource, TResult>(IEnumerable<TSource>? source, Func<TSource, TResult> project) =>
        ProjectSequence(source, project)?.ToList();

    private static bool IsLosslessNumericConversion(Type source, Type target) {
        var from = Nullable.GetUnderlyingType(source);
        var to = Nullable.GetUnderlyingType(target);
        if (from is not null && to is null) return false;
        source = from ?? source;
        target = to ?? target;
        if (source.IsEnum || target.IsEnum) return false;

        return Type.GetTypeCode(source) switch {
            TypeCode.SByte => Type.GetTypeCode(target) is TypeCode.Int16 or TypeCode.Int32 or TypeCode.Int64
                or TypeCode.Single or TypeCode.Double or TypeCode.Decimal,
            TypeCode.Byte => Type.GetTypeCode(target) is TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32
                or TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Single or TypeCode.Double or TypeCode.Decimal,
            TypeCode.Int16 => Type.GetTypeCode(target) is TypeCode.Int32 or TypeCode.Int64
                or TypeCode.Single or TypeCode.Double or TypeCode.Decimal,
            TypeCode.UInt16 or TypeCode.Char => Type.GetTypeCode(target) is TypeCode.Int32 or TypeCode.UInt32
                or TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Single or TypeCode.Double or TypeCode.Decimal,
            TypeCode.Int32 => Type.GetTypeCode(target) is TypeCode.Int64 or TypeCode.Double or TypeCode.Decimal,
            TypeCode.UInt32 => Type.GetTypeCode(target) is TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Double or TypeCode.Decimal,
            TypeCode.Int64 or TypeCode.UInt64 => target == typeof(decimal),
            TypeCode.Single => target == typeof(double),
            _ => false,
        };
    }

    private Expression Visit(CelNode node) {
        return node switch {
            CelConstant { ParsedBytes.IsDefault: false } constant =>
                CompileBytes(constant.ParsedBytes, _valueMode),
            CelConstant constant       => _valueMode ? ValueConstant(constant) : Expression.Constant(constant.Value),
            CelIdentifier identifier   => Visit(identifier),
            CelMember member           => _valueMode ? BuildValueMember(member) : Access(Visit(member.Target), member.Member),
            CelIndex index             => _valueMode ? ValueBinary(nameof(CelValues.Index), Visit(index.Target), Visit(index.Index)) : UnsupportedValueOnly("CEL indexing"),
            CelUnary unary             => BuildUnary(unary),
            CelBinary binary           => BuildBinary(binary),
            CelCall call               => BuildCall(call),
            CelMemberCall call         => _valueMode ? BuildValueMemberCall(call) : BuildMemberCall(call),
            CelConditional conditional => _valueMode ? BuildValueConditional(conditional) : BuildConditional(conditional),
            CelList list               => _valueMode ? BuildValueList(list) : BuildList(list),
            CelMap map                 => _valueMode ? BuildValueMap(map) : BuildMap(map),
            var _                      => throw new ParseException("Unsupported CEL node.", default),
        };
    }

    private Expression Visit(CelIdentifier node) {
        foreach (var scope in _scopes) {
            if (scope.TryGetValue(node.Name, out var local)) {
                return local;
            }
        }

        if (_valueMode) {
            if (TryKnownType(node.Name, out var type)) {
                return Expression.Constant(type, typeof(object));
            }

            return IsContextAlias(node.Name) ? Parameter
                : Expression.Call(ValueMethod(nameof(CelValues.Identifier), 2), ToObject(Parameter),
                                  Expression.Constant(node.Name));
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
        if (_valueMode) {
            var valueOperand = Visit(node.Operand);
            return node.Operator switch {
                "!"   => ValueUnary(nameof(CelValues.Not), valueOperand),
                "-"   => ValueUnary(nameof(CelValues.Negate), valueOperand),
                var _ => throw new ParseException($"Unsupported CEL unary operator '{node.Operator}'.", default),
            };
        }

        try {
            if (node.Operator == "-") {
                var operand = Visit(node.Operand);
                if (IsDynamic(operand)) {
                    return UnwrapValue(ValueUnary(nameof(CelValues.Negate), NormalizeScalar(operand)), typeof(object));
                }

                var integral = IsIntegral(operand.Type);
                Expression negate = integral ? Expression.NegateChecked(operand) : Expression.Negate(operand);
                if (_captureErrors && (integral || (Nullable.GetUnderlyingType(operand.Type) ?? operand.Type) == typeof(decimal))) {
                    _errorSites++;
                    negate = Expression.TryCatch(negate, ArithmeticError<OverflowException>(negate.Type, "overflow"));
                }

                return RequireValue(negate);
            }

            if (node.Operator == "!") {
                if (!_valueMode && _resultType == typeof(bool)) {
                    var operandCanFail = false;
                    var guarded = CompileGuardedBool(() => CompileLogicalOperand(node.Operand), ref operandCanFail);
                    return Expression.Not(guarded);
                }

                return Expression.Not(ToBoolean(Visit(node.Operand)));
            }

            throw new ParseException($"Unsupported CEL unary operator '{node.Operator}'.", default);
        } catch (Exception e) when (e is InvalidOperationException or ArgumentException) {
            throw new ParseException(e.Message, default);
        }
    }

    private Expression BuildBinary(CelBinary node) {
        if (_valueMode) {
            return BuildValueBinary(node.Operator, Visit(node.Left), Visit(node.Right));
        }

        if (node.Operator is "&&" or "||") {
            try {
                bool       leftCanFail  = false;
                bool       rightCanFail = false;
                Expression left;
                Expression right;
                if (UseNullGuards) {
                    left  = CompileGuardedBool(() => CompileLogicalOperand(node.Left), ref leftCanFail);
                    right = CompileGuardedBool(() => CompileLogicalOperand(node.Right), ref rightCanFail);
                } else {
                    var prior = _errorSites;
                    left        = ToBoolean(Visit(node.Left));
                    leftCanFail = _errorSites != prior;
                    prior       = _errorSites;
                    right        = ToBoolean(Visit(node.Right));
                    rightCanFail = _errorSites != prior;
                }

                return BuildLogical(left, right, node.Operator == "||", leftCanFail, rightCanFail);
            } catch (Exception e) when (e is InvalidOperationException or ArgumentException) {
                throw new ParseException(e.Message, default);
            }
        }

        var previousErrors = _errorSites;
        var leftOperand    = Visit(node.Left);
        var leftOpCanFail  = _errorSites != previousErrors;
        previousErrors     = _errorSites;
        var rightOperand   = Visit(node.Right);
        var rightOpCanFail = _errorSites != previousErrors;
        var rightConstant  = rightOperand as ConstantExpression;

        // Binary numeric promotion picks the common non-narrowing representation before either
        // operand converts, so operand order cannot decide whether a wider value narrows
        // (int + long -> long, int + uint -> long, uint + ulong -> ulong, float -> double).
        if (TryNumericPromotion(leftOperand.Type, rightOperand.Type, out var commonType)) {
            leftOperand  = ConvertIfNeeded(leftOperand, commonType);
            rightOperand = ConvertIfNeeded(rightOperand, commonType);
        }

        if (IsNullConstant(leftOperand) || IsNullConstant(rightOperand)) {
            var comparison = TryBuildNullComparison(node.Operator, leftOperand, rightOperand, leftOpCanFail || rightOpCanFail);
            if (comparison is not null) {
                return comparison;
            }
        }

        try {
            if (node.Operator != "in" && (IsDynamic(leftOperand) || IsDynamic(rightOperand))) {
                if (node.Operator is not ("==" or "!=")) {
                    leftOperand  = NormalizeScalar(leftOperand);
                    rightOperand = NormalizeScalar(rightOperand);
                }

                var resultType = node.Operator is "+" or "-" or "*" or "/" or "%" ? typeof(object) : typeof(bool);
                return UnwrapValue(BuildValueBinary(node.Operator, leftOperand, rightOperand), resultType);
            }

            return node.Operator switch {
                "+" when leftOperand.Type == typeof(string) && rightOperand.Type == typeof(string) =>
                    Expression.Call(ConcatMethod, RequireValue(leftOperand), RequireValue(rightOperand)),
                "+" or "-" or "*" or "/" or "%" => BuildArithmetic(node.Operator, leftOperand, rightOperand, rightConstant),
                "==" or "!=" => BuildEquality(node.Operator, leftOperand, rightOperand),
                "<" or "<=" or ">" or ">=" => BuildRelation(node.Operator, leftOperand, rightOperand),
                "in" => BuildContains(rightOperand, leftOperand),
                var _ => throw new ParseException($"Unsupported CEL binary operator '{node.Operator}'.", default),
            };
        } catch (Exception e) when (e is InvalidOperationException or ArgumentException) {
            throw new ParseException(e.Message, default);
        }
    }

    private bool IsDynamic(Expression expression) =>
        _captureErrors && expression.Type == typeof(object) && !IsNullConstant(expression);

    private static Expression NormalizeScalar(Expression expression) =>
        Expression.Call(typeof(CelValues), nameof(CelValues.NormalizeScalar), null, ToObject(expression));

    private static Expression BuildValueBinary(string op, Expression left, Expression right) => op switch {
        "&&" => BuildValueLogical(left, right, false),
        "||" => BuildValueLogical(left, right, true),
        "+"  => ValueBinary(nameof(CelValues.Add), left, right),
        "-"  => ValueBinary(nameof(CelValues.Subtract), left, right),
        "*"  => ValueBinary(nameof(CelValues.Multiply), left, right),
        "/"  => ValueBinary(nameof(CelValues.Divide), left, right),
        "%"  => ValueBinary(nameof(CelValues.Modulo), left, right),
        "==" => ValueBinary(nameof(CelValues.Equal), left, right),
        "!=" => ValueBinary(nameof(CelValues.NotEqual), left, right),
        "<"  => ValueBinary(nameof(CelValues.Less), left, right),
        "<=" => ValueBinary(nameof(CelValues.LessOrEqual), left, right),
        ">"  => ValueBinary(nameof(CelValues.Greater), left, right),
        ">=" => ValueBinary(nameof(CelValues.GreaterOrEqual), left, right),
        "in" => ValueBinary(nameof(CelValues.Contains), right, left),
        var _ => throw new ParseException($"Unsupported CEL binary operator '{op}'.", default),
    };

    private Expression BuildArithmetic(string op, Expression left, Expression right, ConstantExpression? divisor) {
        right = ConvertIfNeeded(right, left.Type);
        var integral = IsIntegral(left.Type);
        var operation = op switch {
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

        Expression result = operation;
        if (_captureErrors) {
            var decimalType = (Nullable.GetUnderlyingType(operation.Type) ?? operation.Type) == typeof(decimal);
            if (op is "/" or "%") {
                if (decimalType || (integral && !IsSafeDivisor(divisor))) {
                    _errorSites++;
                    result = Expression.TryCatch(operation,
                        ArithmeticError<DivideByZeroException>(operation.Type, op == "/" ? "divide by zero" : "modulus by zero"),
                        ArithmeticError<OverflowException>(operation.Type, "overflow"));
                }
            } else if (integral || decimalType) {
                _errorSites++;
                result = Expression.TryCatch(operation, ArithmeticError<OverflowException>(operation.Type, "overflow"));
            }
        }

        return RequireValue(result);
    }

    private static bool IsSafeDivisor(ConstantExpression? divisor) => divisor?.Value switch {
        int n   => n is not (0 or -1),
        long n  => n is not (0 or -1),
        uint n  => n != 0,
        ulong n => n != 0,
        _       => false,
    };

    private static Expression BuildEquality(string op, Expression left, Expression right) {
        if (IsCollection(left.Type) && IsCollection(right.Type)) {
            var equal = Expression.Call(StructuralEqualMethod, ToObject(left), ToObject(right));
            return op == "!=" ? Expression.Not(equal) : equal;
        }

        right = ConvertIfNeeded(right, left.Type);
        return op == "!=" ? Expression.NotEqual(left, right) : Expression.Equal(left, right);
    }

    private Expression BuildRelation(string op, Expression left, Expression right) {
        var comparison = op switch {
            "<"  => ExpressionType.LessThan,
            "<=" => ExpressionType.LessThanOrEqual,
            ">"  => ExpressionType.GreaterThan,
            ">=" => ExpressionType.GreaterThanOrEqual,
            var _ => throw new ParseException($"Unsupported CEL relation '{op}'.", default),
        };

        if (left.Type == typeof(string) && right.Type == typeof(string)) {
            var ordered = Expression.Call(CompareMethod, RequireValue(left), RequireValue(right));
            return Expression.MakeBinary(comparison, ordered, Expression.Constant(0));
        }

        right = ConvertIfNeeded(right, left.Type);
        if (_captureErrors && Nullable.GetUnderlyingType(left.Type) is not null) {
            return RequireValue(Expression.MakeBinary(comparison, left, right, true, null), typeof(bool));
        }

        return Expression.MakeBinary(comparison, left, right);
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
        if (_valueMode) {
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
            "matches" when node.Args.Count == 1 => BuildRegex(target, Visit(node.Args[0])),
            "size" when node.Args.Count == 0 => BuildSize(target),
            var _ => throw new ParseException($"Unsupported CEL member function '{node.Name}'.", default),
        };
    }

    private Expression BuildRegex(Expression target, Expression argument) {
        target   = ConvertIfNeeded(target, typeof(string));
        argument = ConvertIfNeeded(argument, typeof(string));
        if (!_captureErrors) {
            return Expression.Call(RegexMatchMethod, target, argument);
        }

        return UnwrapValue(ValueBinary(nameof(CelValues.Matches), target, argument), typeof(bool));
    }

    private Expression BuildConditional(CelConditional node) {
        var condition = ToBoolean(Visit(node.Condition));
        _nullGuards.Push(null);
        Expression whenTrue;
        Expression whenFalse;
        try {
            whenTrue  = Visit(node.WhenTrue);
            whenFalse = Visit(node.WhenFalse);
        } finally {
            _nullGuards.Pop();
        }
        if (whenTrue is ListInitExpression { Initializers.Count: 0 } left && _listLiterals?.Contains(left) == true
         && FindListElementType(whenFalse.Type) is { } falseElement) {
            whenTrue = BuildList(falseElement, []);
        } else if (whenFalse is ListInitExpression { Initializers.Count: 0 } right && _listLiterals?.Contains(right) == true
                && FindListElementType(whenTrue.Type) is { } trueElement) {
            whenFalse = BuildList(trueElement, []);
        }

        var type = IsNullConstant(whenTrue) && FindListElementType(whenFalse.Type) is { } rightElement
            ? NullableListType(whenFalse.Type, rightElement)
            : IsNullConstant(whenFalse) && FindListElementType(whenTrue.Type) is { } leftElement
                ? NullableListType(whenTrue.Type, leftElement)
                : CommonType(whenTrue.Type, whenFalse.Type);
        var sequenceView = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>);
        return Expression.Condition(condition, Project(whenTrue, type, sequenceView: sequenceView),
                                    Project(whenFalse, type, sequenceView: sequenceView));

        static Type NullableListType(Type list, Type element) =>
            list.IsValueType ? typeof(IEnumerable<>).MakeGenericType(element) : list;
    }

    private Expression BuildList(CelList node) {
        var items = node.Items.Select(Visit).ToArray();
        var elementType = items.Length > 0 && items.All(item => item.Type == items[0].Type)
            ? items[0].Type
            : typeof(object);
        return BuildList(elementType, items);
    }

    private ListInitExpression BuildList(Type elementType, IEnumerable<Expression> items) {
        var list = typeof(List<>).MakeGenericType(elementType);
        var add = list.GetMethod(nameof(List<>.Add), [elementType])
            ?? throw new InvalidOperationException($"Missing {list}.Add({elementType}).");
        var literal = Expression.ListInit(Expression.New(list),
            items.Select(item => Expression.ElementInit(add, ConvertIfNeeded(item, elementType))));
        (_listLiterals ??= new(ReferenceEqualityComparer.Instance)).Add(literal);
        return literal;
    }

    private Expression BuildMap(CelMap node) {
        var count = node.Entries.Count;
        var create = Expression.New(MapConstructor, Expression.Constant(count),
                                    Expression.Constant(CelValues.KeyComparer, typeof(IEqualityComparer<object>)));
        if (count == 0) {
            return create;
        }

        var map = Expression.Variable(create.Type, "map");
        var body = new Expression[count + 2];
        body[0] = Expression.Assign(map, create);
        for (var i = 0; i < count; i++) {
            var entry = node.Entries[i];
            var key = ToObject(RequireValue(Visit(entry.Key), message: "invalid_argument"));
            var add = Expression.Call(map, nameof(Dictionary<,>.TryAdd), null, key, ToObject(Visit(entry.Value)));
            body[i + 1] = Expression.IfThen(Expression.Not(add), Raise(typeof(void), "invalid_argument"));
        }

        if (_captureErrors) {
            _errorSites++;
        }

        body[^1] = map;
        return Expression.Block([map], body);
    }

    private Expression Access(Expression source, string name) {
        var receiver = source == Parameter ? source : RequireValue(source, message: "no such field");
        if (TryAccess(receiver, name, out var expression)) {
            return expression;
        }

        throw new ParseException($"Unknown member '{name}'.", default);
    }

    private Expression BuildMacro(string name, Expression source, IReadOnlyList<CelNode> args) {
        if (args is not [CelIdentifier identifier, _]) {
            throw new ParseException($"CEL macro '{name}' requires an iteration variable and expression.", default);
        }

        source = RequireValue(source);
        var elementType = GetElementType(source.Type);
        var parameter   = Expression.Parameter(elementType, identifier.Name);
        _scopes.Push(new() { [identifier.Name] = parameter });
        try {
            var previousErrors = _errorSites;
            if (name is "exists" or "all") {
                var guards = !_valueMode && _resultType == typeof(bool) ? new List<(ParameterExpression, Expression)>() : null;
                _nullGuards.Push(guards);
                Expression body;
                try {
                    body = Visit(args[1]);
                    if (body.Type != typeof(bool) && body.Type != typeof(bool?)) {
                        body = ToBoolean(body);
                    }
                } finally {
                    _nullGuards.Pop();
                }

                if (_errorSites != previousErrors) {
                    if (guards is { Count: > 0 }) {
                        body = FoldNullGuards(body, guards, Expression.Constant(null, typeof(bool?)));
                    }

                    var captured = body.Type == typeof(bool?)
                        ? CaptureError(Expression.Coalesce(ToObject(body), Expression.Constant(new CelError("no matching overload"), typeof(object))))
                        : CaptureError(body);
                    var predicate = Expression.Lambda(captured, parameter);
                    return UnwrapValue(Expression.Call(typeof(CelValues), nameof(CelValues.Quantify), [elementType],
                                                       source, predicate, Expression.Constant(name == "exists")), typeof(bool));
                }

                if (guards is { Count: > 0 } || body.Type == typeof(bool?)) {
                    if (guards is { Count: > 0 }) {
                        body = FoldNullGuards(body, guards, Expression.Constant(null, typeof(bool?)));
                    } else if (body.Type != typeof(bool?)) {
                        body = Expression.Convert(body, typeof(bool?));
                    }

                    var predicate = Expression.Lambda(body, parameter);
                    return RequireValue(Expression.Call(typeof(CelValues), nameof(CelValues.QuantifyBool), [elementType],
                                                        source, predicate, Expression.Constant(name == "exists")), typeof(bool));
                }

                return name == "exists"
                    ? CallEnumerable(nameof(Enumerable.Any), elementType, source, Expression.Lambda(body, parameter))
                    : CallEnumerable(nameof(Enumerable.All), elementType, source, Expression.Lambda(body, parameter));
            }

            Expression macroBody;
            if (name == "filter") {
                var guards = !_valueMode && _resultType == typeof(bool) ? new List<(ParameterExpression, Expression)>() : null;
                _nullGuards.Push(guards);
                try {
                    macroBody = Visit(args[1]);
                    if (macroBody.Type == typeof(bool?)) {
                        macroBody = Expression.Equal(macroBody, Expression.Constant(true, typeof(bool?)));
                    } else if (macroBody.Type != typeof(bool)) {
                        macroBody = ToBoolean(macroBody);
                        if (macroBody.Type == typeof(bool?)) {
                            macroBody = Expression.Equal(macroBody, Expression.Constant(true, typeof(bool?)));
                        }
                    }
                } finally {
                    _nullGuards.Pop();
                }

                if (guards is { Count: > 0 }) {
                    macroBody = FoldNullGuards(macroBody, guards, Expression.Constant(false));
                }

                return Expression.Call(typeof(Enumerable), nameof(Enumerable.ToList), [elementType],
                                       CallEnumerable(nameof(Enumerable.Where), elementType, source,
                                                      Expression.Lambda(macroBody, parameter)));
            }

            _nullGuards.Push(null);
            try {
                macroBody = Visit(args[1]);
            } finally {
                _nullGuards.Pop();
            }

            return BuildMapMacro(source, elementType, parameter, macroBody);
        } finally {
            _scopes.Pop();
        }
    }

    private static Expression BuildMapMacro(
        Expression          source,
        Type                elementType,
        ParameterExpression parameter,
        Expression          body
    ) => Expression.Call(typeof(CelCompileVisitor), nameof(MapToList), [elementType, body.Type],
                         source, Expression.Lambda(body, parameter));

    private static List<TResult> MapToList<TSource, TResult>(IEnumerable<TSource> source, Func<TSource, TResult> selector) =>
        source.Select(selector).ToList();

    private static Expression CallEnumerable(
        string           name,
        Type             elementType,
        Expression       source,
        LambdaExpression lambda
    ) {
        return Expression.Call(typeof(Enumerable), name, [elementType], source, lambda);
    }

    private Expression BuildContains(Expression source, Expression value) {
        if (source.Type == typeof(string)) {
            return CallString(source, ContainsMethod, value);
        }

        if (IsDynamic(source) || source.Type == typeof(byte[])) {
            return UnwrapValue(ValueBinary(nameof(CelValues.Contains), source, value), typeof(bool));
        }

        source = RequireValue(source);
        if (TryGetDictionaryContainsKey(source.Type, out var containsKey, out var keyType)) {
            var key = ConvertIfNeeded(RequireValue(value, message: "no such key"), keyType);
            return Expression.Call(source, containsKey, key);
        }

        if (!IsCollection(source.Type)) {
            throw new ParseException($"Type '{source.Type}' is not enumerable.", default);
        }

        var contains = Expression.Call(typeof(CelValues), nameof(CelValues.ContainsElement), null,
                                       ConvertIfNeeded(source, typeof(IEnumerable)), ToObject(value));
        return UnwrapValue(contains, typeof(bool));
    }

    private Expression BuildSize(Expression source) {
        source = RequireValue(source);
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

    private Expression CallString(Expression source, MethodInfo method, Expression argument) {
        return Expression.Call(RequireValue(ConvertIfNeeded(source, typeof(string))), method,
                               RequireValue(ConvertIfNeeded(argument, typeof(string))));
    }

    private static Type GetElementType(Type type) =>
        FindElementType(type) ?? throw new ParseException($"Type '{type}' is not enumerable.", default);

    private static bool IsList(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>);

    private static Type? FindListElementType(Type type) {
        if (IsList(type)) {
            return type.GetGenericArguments()[0];
        }

        return IsCollection(type) && type != typeof(byte[]) && !typeof(IDictionary).IsAssignableFrom(type)
            && !TryGetDictionaryKeyType(type, out _) ? FindElementType(type) : null;
    }

    private static Type? FindElementType(Type type) {
        if (type.IsArray) {
            return type.GetElementType();
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>)) {
            return type.GetGenericArguments()[0];
        }

        foreach (var item in type.GetInterfaces()) {
            if (item.IsGenericType && item.GetGenericTypeDefinition() == typeof(IEnumerable<>)) {
                return item.GetGenericArguments()[0];
            }
        }

        return null;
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

    private static Type CommonType(Type left, Type right, HashSet<(Type Left, Type Right)>? path = null) {
        if (left == right) {
            return left;
        }

        if (left.IsAssignableFrom(right)) {
            return left;
        }

        if (right.IsAssignableFrom(left)) {
            return right;
        }

        if (FindListElementType(left) is { } leftElement && FindListElementType(right) is { } rightElement) {
            path ??= [];
            if (!path.Add((left, right))) return typeof(object);
            var element = CommonType(leftElement, rightElement, path);
            return typeof(IEnumerable<>).MakeGenericType(element);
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

        var previousErrors = _errorSites;
        var argument = Visit(node);
        return Has(argument, _errorSites != previousErrors);
    }

    private static Expression Has(Expression expression, bool canFail = false) {
        if (expression.Type.IsValueType && Nullable.GetUnderlyingType(expression.Type) is null) {
            var present = Expression.Constant(true);
            return canFail ? Expression.Block(expression, present) : present;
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
    private static Expression? TryBuildNullComparison(string op, Expression left, Expression right, bool canFail) {
        switch (op) {
            case "==" or "!=":
                var other = IsNullConstant(left) ? right : left;
                if (other.Type.IsValueType && Nullable.GetUnderlyingType(other.Type) is null) {
                    // A non-nullable value operand has a different type than null, so the
                    // comparison is decided statically.
                    var unequal = Expression.Constant(op == "!=");
                    return canFail ? Expression.Block(other, unequal) : unequal;
                }

                return null;
            case "<" or "<=" or ">" or ">=":
                throw new ParseException($"Operator '{op}' has no binding for null.", default);
            default:
                return null;
        }
    }

    private Expression ToBoolean(Expression expression) {
        if (expression.Type == typeof(bool)) {
            return expression;
        }

        if (expression.Type == typeof(bool?)) {
            return _captureErrors
                ? RequireValue(expression, typeof(bool))
                : Expression.Equal(expression, Expression.Constant(true, typeof(bool?)));
        }

        if (IsNullConstant(expression)) {
            if (UseNullGuards) {
                return Expression.Constant(null, typeof(bool?));
            }

            if (!_captureErrors) {
                return Expression.Constant(false);
            }

            _errorSites++;
            return Raise(typeof(bool), "no matching overload");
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

    private static Expression BuildValueLogical(Expression left, Expression right, bool dominant) {
        var value = Expression.Variable(typeof(object), "left");
        var truth = dominant ? nameof(CelValues.IsTrue) : nameof(CelValues.IsFalse);
        return Expression.Block([value], Expression.Assign(value, ToObject(left)),
            Expression.Condition(Expression.Call(ValueMethod(truth, 1), value),
                Expression.Constant(dominant, typeof(object)),
                ValueBinary(dominant ? nameof(CelValues.Or) : nameof(CelValues.And), value, right)));
    }

    private Expression CompileLogicalOperand(CelNode node) {
        var operand = Visit(node);
        return operand.Type == typeof(bool?) ? operand : ToBoolean(operand);
    }

    private Expression CompileGuardedBool(Func<Expression> build, ref bool canFail) {
        var previousErrors = _errorSites;
        var guards = new List<(ParameterExpression, Expression)>();
        _nullGuards.Push(guards);
        Expression expression;
        try {
            expression = build();
        } finally {
            _nullGuards.Pop();
        }

        canFail = _errorSites != previousErrors;
        return guards.Count > 0 ? FoldNullGuards(expression, guards, Expression.Constant(null, typeof(bool?))) : expression;
    }

    private static Expression FoldNullGuards(
        Expression                                            body,
        List<(ParameterExpression Variable, Expression Value)> guards,
        Expression                                            fallback
    ) {
        var wrapped = body.Type == fallback.Type ? body : Expression.Convert(body, fallback.Type);
        for (var i = guards.Count - 1; i >= 0; i--) {
            var (variable, value) = guards[i];
            var notNull = Expression.NotEqual(variable, Expression.Constant(null, variable.Type));
            var guarded = Expression.Condition(notNull, wrapped, fallback);
            wrapped = Expression.Block([variable], Expression.Assign(variable, value), guarded);
        }

        return wrapped;
    }

    private static Expression BuildLogical(Expression left, Expression right, bool dominant, bool leftCanFail, bool rightCanFail) {
        if (!leftCanFail && !rightCanFail && left.Type == typeof(bool) && right.Type == typeof(bool)) {
            return dominant ? Expression.OrElse(left, right) : Expression.AndAlso(left, right);
        }

        if (!leftCanFail && !rightCanFail) {
            if (left.Type == typeof(bool)) {
                var trueVal = Expression.Constant(true, typeof(bool?));
                var falseVal = Expression.Constant(false, typeof(bool?));
                return dominant
                    ? Expression.Condition(left, trueVal, right)
                    : Expression.Condition(left, right, falseVal);
            }

            var leftVar = Expression.Variable(typeof(bool?), "left");
            var rightVar = Expression.Variable(typeof(bool?), "right");
            var rhs = right.Type == typeof(bool?) ? right : Expression.Convert(right, typeof(bool?));
            var domConst = Expression.Constant(dominant, typeof(bool?));
            var nonDomConst = Expression.Constant(!dominant, typeof(bool?));
            var unknownConst = Expression.Constant(null, typeof(bool?));

            var checkRight = Expression.Block(
                [rightVar],
                Expression.Assign(rightVar, rhs),
                Expression.Condition(
                    Expression.Equal(rightVar, domConst),
                    domConst,
                    Expression.Condition(
                        Expression.AndAlso(Expression.Equal(leftVar, nonDomConst), Expression.Equal(rightVar, nonDomConst)),
                        nonDomConst,
                        unknownConst)));

            return Expression.Block(
                [leftVar],
                Expression.Assign(leftVar, left),
                Expression.Condition(Expression.Equal(leftVar, domConst), domConst, checkRight));
        }

        if (!leftCanFail) {
            if (left.Type == typeof(bool)) {
                if (right.Type == typeof(bool)) {
                    return dominant ? Expression.OrElse(left, right) : Expression.AndAlso(left, right);
                }

                return dominant
                    ? Expression.Condition(left, Expression.Constant(true, typeof(bool?)), right)
                    : Expression.Condition(left, right, Expression.Constant(false, typeof(bool?)));
            }

            // Left can be null (non-throwing); convert bool? null to EvaluationError only if needed.
            var leftVar = Expression.Variable(typeof(bool?), "left");
            var domConst = Expression.Constant(dominant, typeof(bool?));
            var nonDomConst = Expression.Constant(!dominant, typeof(bool?));
            var rightRecovered = WrapRightLogical(right, leftVar, nonDomConst, dominant, unknownIsError: true);
            return Expression.Block(
                [leftVar],
                Expression.Assign(leftVar, left),
                Expression.Condition(Expression.Equal(leftVar, domConst), Expression.Constant(dominant), rightRecovered));
        }

        // A left-side error still allows the right operand to determine the result.
        var failure = Expression.Variable(typeof(EvaluationError), "failure");
        var error   = Expression.Parameter(typeof(EvaluationError), "error");
        var lExpr   = left.Type == typeof(bool?) ? Expression.Coalesce(left, Raise(typeof(bool), "no matching overload")) : left;
        var recoveredLeft = Expression.TryCatch(lExpr,
            Expression.Catch(error, Expression.Block(Expression.Assign(failure, error), Expression.Constant(!dominant))));
        var rExpr = right.Type == typeof(bool?) ? Expression.Coalesce(right, Raise(typeof(bool), "no matching overload")) : right;
        if (rightCanFail || right.Type == typeof(bool?)) {
            rExpr = Expression.TryCatch(rExpr, Expression.Catch(error,
                Expression.Throw(Expression.Coalesce(failure, error), typeof(bool))));
        }

        var logical = dominant ? Expression.OrElse(recoveredLeft, rExpr) : Expression.AndAlso(recoveredLeft, rExpr);
        return Expression.Block([failure], Expression.Condition(Expression.Equal(logical, Expression.Constant(dominant)),
            Expression.Constant(dominant),
            Expression.Condition(Expression.ReferenceEqual(failure, Expression.Constant(null, failure.Type)),
                Expression.Constant(!dominant), Expression.Throw(failure, typeof(bool)))));

        static Expression WrapRightLogical(Expression right, ParameterExpression leftVar, ConstantExpression nonDomConst, bool dominant, bool unknownIsError) {
            var rhs = right.Type == typeof(bool?) ? Expression.Coalesce(right, Raise(typeof(bool), "no matching overload")) : right;
            var rightVar = Expression.Variable(typeof(bool), "r");
            var errParam = Expression.Parameter(typeof(EvaluationError), "error");
            var onRightSuccess = Expression.Condition(
                Expression.Equal(rightVar, Expression.Constant(dominant)),
                Expression.Constant(dominant),
                Expression.Condition(
                    Expression.Equal(leftVar, nonDomConst),
                    Expression.Constant(!dominant),
                    Raise(typeof(bool), "no matching overload")));
            var body = Expression.Block([rightVar], Expression.Assign(rightVar, rhs), onRightSuccess);
            return unknownIsError ? body : Expression.TryCatch(body, Expression.Catch(errParam, Expression.Constant(!dominant)));
        }
    }

    private Expression RequireValue(Expression expression, Type? resultType = null, string message = "no matching overload") {
        if (!_captureErrors || expression is ConstantExpression { Value: not null } or NewExpression or NewArrayExpression or ListInitExpression
         || (expression.Type.IsValueType && Nullable.GetUnderlyingType(expression.Type) is null)) {
            return expression;
        }

        if (!_valueMode && _resultType == typeof(bool) && _nullGuards.TryPeek(out var guards) && guards is not null) {
            var variable = Expression.Variable(expression.Type, "guarded");
            guards.Add((variable, expression));
            return Nullable.GetUnderlyingType(expression.Type) is not null
                ? Expression.Property(variable, "Value")
                : variable;
        }

        _errorSites++;
        return Expression.Coalesce(expression, Raise(resultType ?? expression.Type, message));
    }

    private static CatchBlock ArithmeticError<T>(Type resultType, string message) where T : ArithmeticException =>
        Expression.Catch(typeof(T), Raise(resultType, message));

    private static Expression Raise(Type resultType, string message) =>
        Expression.Throw(Expression.New(EvaluationErrorConstructor, Expression.Constant(new CelError(message))), resultType);

    private static Expression CaptureError(Expression expression) {
        var error = Expression.Parameter(typeof(EvaluationError), "error");
        return Expression.TryCatch(ToObject(expression), Expression.Catch(error,
            ToObject(Expression.Property(error, nameof(EvaluationError.Value)))));
    }

    private Expression UnwrapValue(Expression expression, Type resultType) {
        if (!_captureErrors) {
            return ConvertIfNeeded(expression, resultType);
        }

        _errorSites++;
        var result = Expression.Variable(typeof(object), "result");
        return Expression.Block([result], Expression.Assign(result, expression),
            Expression.Condition(Expression.TypeIs(result, typeof(CelError)),
                Expression.Throw(Expression.New(EvaluationErrorConstructor, Expression.Convert(result, typeof(CelError))), resultType),
                ConvertIfNeeded(result, resultType)));
    }

    private sealed class EvaluationError(CelError value) : Exception(value.Message)
    {
        public CelError Value { get; } = value;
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
