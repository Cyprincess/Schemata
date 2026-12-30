using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Schemata.Expressions.Skeleton;
using Xunit;

namespace Schemata.Expressions.Cel.Tests;

public class CelCompilerShould
{
    private readonly CelCompiler _compiler = new();

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("1 < 2", true)]
    [InlineData("1 > 2", false)]
    [InlineData("full_name == 'Alice'", true)]
    [InlineData("full_name == 'Bob'", false)]
    public void Compile_BooleanAndComparisonExpressions_ReturnExpectedValue(string source, bool expected) {
        var tree       = _compiler.Parse(source);
        var expression = _compiler.Compile<Student, bool>(tree);
        var func       = expression.Compile();

        Assert.Equal(expected, func(new() { FullName = "Alice" }));
    }

    [Fact]
    public void Compile_HasProperty_ReturnsPresenceCheck() {
        var tree       = _compiler.Parse("has(full_name)");
        var expression = _compiler.Compile<Student, bool>(tree);
        var func       = expression.Compile();

        Assert.True(func(new() { FullName  = "Alice" }));
        Assert.False(func(new() { FullName = null }));
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData(null, false)]
    [InlineData("Alice", true)]
    public void Has_Typed_Nullable_Presence_Is_Stable_In_Logical_Expressions(string? name, bool expected) {
        var row = new Student { FullName = name };
        var plain = _compiler.Parse("has(full_name)");
        var disjunction = _compiler.Parse("has(full_name) || false");
        var fallible = _compiler.Parse("has(s.full_name) || (s.score / 0 > 0 && false)");
        var options = new ExpressionCompileOptions { ContextAlias = "s" };

        Assert.Equal(expected, _compiler.Compile<Student, bool>(plain).Compile()(row));
        Assert.Equal(expected, _compiler.Compile<Student, bool>(disjunction).Compile()(row));
        Assert.Equal(expected, _compiler.Compile<Student, object>(fallible, options).Compile()(row));
        Assert.Equal(expected, _compiler.Compile<Student, bool>(fallible, options).Compile()(row));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public void Has_Tests_Dictionary_Key_Presence_Independently_Of_Its_Value() {
        var has = _compiler.Compile<IReadOnlyDictionary<string, object?>, bool>(
            _compiler.Parse("has(student.full_name) || false")).Compile();
        var read = _compiler.Compile<IReadOnlyDictionary<string, object?>, object?>(
            _compiler.Parse("student.full_name")).Compile();
        var student = new Dictionary<string, object?>();
        var context = new Dictionary<string, object?> { ["student"] = student };

        Assert.False(has(context));
        Assert.True(DynamicValues.IsMissing(read(context)));

        student["full_name"] = null;
        Assert.True(has(context));
        Assert.Null(read(context));

        student["full_name"] = "Alice";
        Assert.True(has(context));
        Assert.Equal("Alice", read(context));
    }

    [Fact]
    public void Has_OnDictionaryKey_UsesContainsKey() {
        var tree       = _compiler.Parse("has(labels.owner)");
        var expression = _compiler.Compile<Student, bool>(tree);
        var func       = expression.Compile();

        Assert.True(func(new() { Labels  = new() { ["owner"] = "ops" } }));
        Assert.False(func(new() { Labels = new() { ["team"]  = "ops" } }));
    }

    [Fact]
    public void Has_OnUndeclaredIdentifier_Throws() {
        var tree = _compiler.Parse("has(missing_field)");

        Assert.Throws<ExpressionException>(() => _compiler.Compile<Student, bool>(tree));
    }

    [Fact]
    public void Compile_ExactVariableAndSnakeCaseMember_BindsVariableAndPascalCaseMember() {
        var tree       = _compiler.Parse("studentProfile.full_name == 'Alice'");
        var expression = _compiler.Compile<StudentProfile, bool>(tree);
        var func       = expression.Compile();

        Assert.True(func(new() { FullName  = "Alice" }));
        Assert.False(func(new() { FullName = "Bob" }));
    }

    [Fact]
    public void Compile_SnakeCaseVariable_DoesNotBindCamelCaseParameter() {
        var tree = _compiler.Parse("student_profile.full_name == 'Alice'");

        Assert.Throws<ExpressionException>(() => _compiler.Compile<StudentProfile, bool>(tree));
    }

    [Theory]
    [InlineData("ready ? 'go' : 'stop'", true, "go")]
    [InlineData("ready ? 'go' : 'stop'", false, "stop")]
    [InlineData("ready ? (verified ? 'verified' : 'pending') : 'blocked'", true, "pending")]
    public void Compile_TernaryOperator_SelectsExpectedBranch(string source, bool ready, string expected) {
        var tree       = _compiler.Parse(source);
        var expression = _compiler.Compile<Student, string>(tree);
        var func       = expression.Compile();

        Assert.Equal(expected, func(new() { Ready = ready }));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public void Untaken_Byte_Membership_Does_Not_Change_A_String_Result() {
        var tree = _compiler.Parse("(ready || (97 in b'a')) ? 'yes' : 'no'");
        var row = new Student { Ready = true };

        Assert.Equal("yes", _compiler.Compile<Student, string>(tree).Compile()(row));
        Assert.Equal(new CelError("no matching overload"), _compiler.Compile<Student, object>(tree).Compile()(new()));
    }

    [Theory]
    [InlineData("full_name.contains('lic')", true)]
    [InlineData("full_name.startsWith('Al')", true)]
    [InlineData("full_name.endsWith('ce')", true)]
    [InlineData("full_name.matches('^A.*e$')", true)]
    [InlineData("full_name.size() == 5", true)]
    [InlineData("full_name + '!' == 'Alice!'", true)]
    [InlineData("full_name < 'Bob'", true)]
    [InlineData("full_name > 'Bob'", false)]
    public void Compile_StringMemberFunctions_ReturnExpectedResult(string source, bool expected) {
        var tree       = _compiler.Parse(source);
        var expression = _compiler.Compile<Student, bool>(tree);
        var func       = expression.Compile();

        Assert.Equal(expected, func(new() { FullName = "Alice" }));
    }

    [Theory]
    [InlineData("size(full_name) == 5", true)]
    [InlineData("size(scores) == 3", true)]
    public void Compile_SizeFunction_ReturnsStringLengthOrListCount(string source, bool expected) {
        var tree       = _compiler.Parse(source);
        var expression = _compiler.Compile<Student, bool>(tree);
        var func       = expression.Compile();

        Assert.Equal(expected, func(new() { FullName = "Alice", Scores = [70L, 85L, 95L] }));
    }

    [Theory]
    [InlineData("2 in [1, 2, 3]", true)]
    [InlineData("4 in [1, 2, 3]", false)]
    public void Compile_InOperator_ChecksListMembership(string source, bool expected) {
        var tree       = _compiler.Parse(source);
        var expression = _compiler.Compile<Student, bool>(tree);
        var func       = expression.Compile();

        Assert.Equal(expected, func(new()));
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("[score]", false, 70L)]
    [InlineData("ready ? [score] : []", true, 70L)]
    [InlineData("ready ? [score] : []", false, null)]
    [InlineData("[score].filter(x, x > 50)", false, 70L)]
    public void Typed_List_Literals_Can_Be_Returned_As_Lists_Of_Boxed_Values(
        string source, bool ready, long? expected
    ) {
        var tree = _compiler.Parse(source);
        var evaluate = _compiler.Compile<Student, List<object?>>(tree).Compile();
        var row = new Student { Score = 70, Ready = ready };
        var result = evaluate(row);

        if (expected is long score) {
            Assert.Equal(score, Assert.Single(result));
        } else {
            Assert.Empty(result);
        }
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("ready ? [score] : null", true, 70L)]
    [InlineData("ready ? [score] : null", false, null)]
    [InlineData("ready ? null : scores.filter(s, s > 50)", false, 85L)]
    [InlineData("ready ? null : scores.filter(s, s > 50)", true, null)]
    public void List_Result_Preserves_Null_And_Projects_The_Selected_List(string source, bool ready, long? expected) {
        var evaluate = _compiler.Compile<Student, List<object?>?>(_compiler.Parse(source)).Compile();

        var result = evaluate(new() { Ready = ready, Score = 70, Scores = [85, 0] });

        if (expected is long score) {
            Assert.NotNull(result);
            Assert.Equal(score, Assert.Single(result));
        } else {
            Assert.Null(result);
        }
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public void Empty_Literal_Can_Be_Returned_As_A_Typed_Sequence() {
        var evaluate = _compiler.Compile<Student, IEnumerable<long>>(_compiler.Parse("[]")).Compile();

        Assert.Empty(evaluate(new()));
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("[score, null]", true)]
    [InlineData("ready ? [score, null] : []", true)]
    [InlineData("ready ? [score, null] : []", false)]
    public void Typed_Sequence_Literal_Preserves_Values_And_Null(string source, bool ready) {
        var evaluate = _compiler.Compile<Student, IEnumerable<long?>>(_compiler.Parse(source)).Compile();
        long?[] expected = ready ? [long.MaxValue, null] : [];

        Assert.Equal(expected, evaluate(new() { Ready = ready, Score = long.MaxValue }));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public void Typed_Sequence_Projection_Captures_The_Result_Before_Returning() {
        var evaluate = _compiler.Compile<Student, IEnumerable<long>>(_compiler.Parse("ages")).Compile();
        var input = new Student { Ages = [int.MaxValue] };

        var result = evaluate(input);
        input.Ages[0] = int.MinValue;

        Assert.Equal(new[] { (long)int.MaxValue }, result);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public void Custom_Function_Keeps_The_Index_When_Its_Result_Is_Boxed() {
        var options = new ExpressionCompileOptions();
        options.Functions["indexed"] = new(args => {
            var score = Expression.Parameter(typeof(long), "score");
            var index = Expression.Parameter(typeof(int), "index");
            var selector = Expression.Lambda<Func<long, int, long>>(
                Expression.Add(score, Expression.Convert(index, typeof(long))), score, index);
            var values = Expression.Call(typeof(Enumerable), nameof(Enumerable.Select), [typeof(long), typeof(long)], args[0], selector);
            return Expression.Call(typeof(Enumerable), nameof(Enumerable.ToList), [typeof(long)], values);
        });
        var evaluate = _compiler.Compile<Student, List<object?>>(_compiler.Parse("indexed(scores)"), options).Compile();

        Assert.Equal(new object?[] { 70L, 71L, 72L }, evaluate(new() { Scores = [70, 70, 70] }));
        Assert.Empty(evaluate(new()));
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("copied(scores)", true)]
    [InlineData("ready ? copied(scores) : [90]", false)]
    public void Custom_List_Initialization_Keeps_Constructor_Items(string source, bool append) {
        var options = new ExpressionCompileOptions();
        options.Functions["copied"] = new(args => {
            var copy = typeof(List<long>).GetConstructor([typeof(IEnumerable<long>)])!;
            var list = Expression.New(copy, args[0]);
            var add = typeof(List<long>).GetMethod(nameof(List<long>.Add))!;
            ElementInit[] initializers = append ? [Expression.ElementInit(add, Expression.Constant(90L))] : [];
            return Expression.ListInit(list, initializers);
        });
        var evaluate = _compiler.Compile<Student, IEnumerable<object?>>(_compiler.Parse(source), options).Compile();

        object?[] expected = append ? [70L, 80L, 90L] : [70L, 80L];
        Assert.Equal(expected, evaluate(new() { Ready = true, Scores = [70, 80] }));
        if (!append) Assert.Equal(new object?[] { 90L }, evaluate(new() { Ready = false, Scores = [70, 80] }));
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("scores.map(s, [s])", 70L)]
    [InlineData("scores.map(s, s > 70 ? [s] : [])", null)]
    [InlineData("ready ? scores.map(s, []) : scores.map(s, [s])", 70L)]
    public void Map_Results_Project_Nested_Boxed_Lists(string source, long? firstScore) {
        var evaluate = _compiler.Compile<Student, List<List<object?>>>(_compiler.Parse(source)).Compile();

        var result = evaluate(new() { Scores = [70, 90] });

        Assert.Collection(result, first => {
            if (firstScore is long score) {
                Assert.Equal(score, Assert.Single(first));
            } else {
                Assert.Empty(first);
            }
        }, second => Assert.Equal(90L, Assert.Single(second)));
        Assert.Empty(evaluate(new()));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public void Conditional_Maps_Project_Only_The_Selected_Nested_Lists() {
        var tree = _compiler.Parse("ready ? scores.map(s, [s]) : scores.map(s, [])");
        var evaluate = _compiler.Compile<Student, List<List<object?>>>(tree).Compile();

        Assert.Collection(evaluate(new() { Ready = true, Scores = [70, 90] }),
            first => Assert.Equal(70L, Assert.Single(first)), second => Assert.Equal(90L, Assert.Single(second)));
        Assert.Collection(evaluate(new() { Scores = [70, 90] }), first => Assert.Empty(first), second => Assert.Empty(second));
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("ready ? segment : null", true)]
    [InlineData("ready ? null : segment", false)]
    public void Value_Type_List_Conditional_Can_Select_Null(string source, bool presentWhenReady) {
        var evaluate = _compiler.Compile<Student, object?>(_compiler.Parse(source)).Compile();
        var segment = new ArraySegment<long>([14, 85, 39], 1, 1);

        Assert.Null(evaluate(new() { Ready = !presentWhenReady, Segment = segment }));
        Assert.Equal(85L, Assert.Single(Assert.IsAssignableFrom<IEnumerable<long>>(
            evaluate(new() { Ready = presentWhenReady, Segment = segment }))));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public void Reading_A_Recursive_Untyped_List_Does_Not_Traverse_It() {
        var list = new ArrayList { 85L };
        list.Add(list);
        var evaluate = _compiler.Compile<IReadOnlyDictionary<string, object?>, object>(_compiler.Parse("items")).Compile();

        Assert.Same(list, evaluate(new Dictionary<string, object?> { ["items"] = list }));
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("[score]")]
    [InlineData("scores.map(s, s)")]
    public void List_Projection_Rejects_Narrowing_Of_Long_Elements(string source) {
        var tree = _compiler.Parse(source);

        Assert.Throws<ExpressionException>(() => _compiler.Compile<Student, List<int>>(tree));
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("[age]")]
    [InlineData("ages.map(a, a)")]
    public void List_Projection_Widens_Int_Elements_Exactly(string source) {
        var evaluate = _compiler.Compile<Student, List<long>>(_compiler.Parse(source)).Compile();
        Assert.Equal(int.MinValue, Assert.Single(evaluate(new() { Age = int.MinValue, Ages = [int.MinValue] })));
        Assert.Equal(int.MaxValue, Assert.Single(evaluate(new() { Age = int.MaxValue, Ages = [int.MaxValue] })));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public void List_Projection_Rejects_Potential_Loss_Of_Long_Precision() {
        var tree = _compiler.Parse("scores.map(s, s)");

        Assert.Throws<ExpressionException>(() => _compiler.Compile<Student, List<double>>(tree));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public void Counting_A_Conditional_List_Does_Not_Read_Its_Children() {
        var reads = 0;
        var evaluate = _compiler.Compile<Student, bool>(_compiler.Parse(
            "size(ready ? groups : [[]]) == 1 && groups.exists(g, g.exists(v, v == 1))")).Compile();

        Assert.True(evaluate(new() { Ready = true, Groups = [ReadOnce()] }));

        IEnumerable<long> ReadOnce() {
            if (++reads == 1) yield return 1;
        }
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("ready ? groups : [[]]")]
    [InlineData("ready ? groups.map(g, g) : groups.map(g, [])")]
    public void Conditional_Lists_Retain_Their_Requested_Inner_Type(string source) {
        var evaluate = _compiler.Compile<Student, List<List<long>>>(_compiler.Parse(source)).Compile();
        var row = new Student { Ready = true, Groups = [new[] { long.MaxValue }] };

        Assert.Equal(long.MaxValue, Assert.Single(Assert.Single(evaluate(row))));
        row.Ready = false;
        Assert.Empty(Assert.Single(evaluate(row)));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public void Nested_Boxed_List_Projection_Preserves_Empty_And_Heterogeneous_Elements() {
        var tree = _compiler.Parse("[[], [score, 'absent'], [score]]");
        var evaluate = _compiler.Compile<Student, List<List<object?>>>(tree).Compile();

        Assert.Collection(evaluate(new() { Score = 70 }), first => Assert.Empty(first),
            second => Assert.Equal(new object?[] { 70L, "absent" }, second),
            third => Assert.Equal(70L, Assert.Single(third)));
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("[score]", "size(items) == 1 && items[0] == 70")]
    [InlineData("scores.filter(s, s > 80)", "size(items) == 1 && items[0] == 85")]
    [InlineData("scores.map(s, [s])", "size(items) == 2 && items[1][0] == 85")]
    [InlineData("[[score], [], 'absent']", "size(items[1]) == 0 && items[0][0] == 70 && items[2] == 'absent'")]
    [InlineData("scores.filter(s, s > 100)", "size(items) == 0")]
    [InlineData("ready ? [score] : null", "items == null")]
    [InlineData("b'a'", "items == b'a'")]
    public void Object_Results_Can_Be_Reevaluated_In_A_Dictionary(string source, string expression) {
        var produce = _compiler.Compile<Student, object?>(_compiler.Parse(source)).Compile();
        var consume = _compiler.Compile<IReadOnlyDictionary<string, object?>, object>(_compiler.Parse(expression)).Compile();

        var value = produce(new() { Score = 70, Scores = [70, 85] });

        Assert.Equal(true, consume(new Dictionary<string, object?> { ["items"] = value }));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public void List_Evaluation_Error_Survives_A_Dictionary_Round_Trip() {
        var produce = _compiler.Compile<Student, object>(_compiler.Parse("scores.map(s, score / s)")).Compile();
        var consume = _compiler.Compile<IReadOnlyDictionary<string, object?>, object>(_compiler.Parse("size(items)")).Compile();

        var failed = produce(new() { Score = 70, Scores = [2, 0] });

        Assert.Equal(new CelError("divide by zero"), consume(new Dictionary<string, object?> { ["items"] = failed }));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public void A_Typed_Literal_Returns_Boxed_Values_Through_A_List_Interface() {
        var tree = _compiler.Parse("[score]");
        var evaluate = _compiler.Compile<Student, IReadOnlyList<object?>>(tree).Compile();

        Assert.Equal(70L, Assert.Single(evaluate(new() { Score = 70 })));
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("(ready ? [score] : scores.filter(s, true)).exists(x, x == 70)", true, true)]
    [InlineData("(ready ? [score] : scores.filter(s, true)).exists(x, x == 70)", false, false)]
    [InlineData("(ready ? scores : [score]).exists(x, x == 70)", true, false)]
    [InlineData("(ready ? scores : [score]).exists(x, x == 70)", false, true)]
    [InlineData("(ready ? [] : scores).exists(x, x > 0)", true, false)]
    [InlineData("(ready ? [] : scores).exists(x, x > 0)", false, true)]
    public void Conditional_List_Macros_Accept_Compatible_Branch_Shapes(string source, bool ready, bool expected) {
        var tree = _compiler.Parse(source);
        var predicate = _compiler.Compile<Student, bool>(tree).Compile();

        Assert.Equal(expected, predicate(new() { Ready = ready, Score = 70, Scores = [85, 0] }));
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("[score]", false, 70L)]
    [InlineData("[score].filter(x, x > 50)", false, 70L)]
    [InlineData("[score].filter(x, x > 80)", false, null)]
    [InlineData("ready ? [score] : []", false, null)]
    [InlineData("ready ? scores : [score]", true, 85L)]
    [InlineData("ready ? scores : [score]", false, 70L)]
    public void Compatible_List_Expressions_Return_Requested_Typed_Elements(string source, bool ready, long? expected) {
        var tree = _compiler.Parse(source);
        var evaluate = _compiler.Compile<Student, List<long>>(tree).Compile();
        var result = evaluate(new() { Ready = ready, Score = 70, Scores = [85] });

        if (expected is long score) {
            Assert.Equal(score, Assert.Single(result));
        } else {
            Assert.Empty(result);
        }
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public void A_Nested_List_Returns_The_Requested_Nested_Type() {
        var tree = _compiler.Parse("[[score], [score + 1]]");
        var result = _compiler.Compile<Student, List<List<long>>>(tree).Compile()(new() { Score = 70 });

        Assert.Collection(result, first => Assert.Equal(70L, Assert.Single(first)),
            second => Assert.Equal(71L, Assert.Single(second)));
    }

    [Fact]
    public void Compile_ListLiteral_AllowsMemberSizeAccess() {
        var tree       = _compiler.Parse("[1, 2, 3].size() == 3");
        var expression = _compiler.Compile<Student, bool>(tree);
        var func       = expression.Compile();

        Assert.True(func(new()));
    }

    [Theory]
    [InlineData("scores.exists(score, score > 90)", true)]
    [InlineData("scores.exists(score, score > 100)", false)]
    [InlineData("scores.all(score, score >= 70)", true)]
    [InlineData("scores.all(score, score > 80)", false)]
    [InlineData("scores.filter(score, score > 80).size() == 2", true)]
    [InlineData("scores.filter(score, score > 90).size() == 1", true)]
    [InlineData("scores.map(score, score + 1).contains(86)", true)]
    [InlineData("scores.map(score, score + 1).contains(70)", false)]
    public void Compile_ListMacros_ReturnExpectedResult(string source, bool expected) {
        var tree       = _compiler.Parse(source);
        var expression = _compiler.Compile<Student, bool>(tree);
        var func       = expression.Compile();

        Assert.Equal(expected, func(new() { Scores = [70L, 85L, 95L] }));
    }

    [Theory]
    [InlineData("false && full_name.size() > 0", false)]
    [InlineData("true || full_name.size() > 0", true)]
    [InlineData("null && false", false)]
    [InlineData("null || true", true)]
    public void Compile_LogicalOperators_ShortCircuitAndTolerateNull(string source, bool expected) {
        var tree       = _compiler.Parse(source);
        var expression = _compiler.Compile<Student, bool>(tree);
        var func       = expression.Compile();

        Assert.Equal(expected, func(new() { FullName = null }));
    }

    [Theory]
    [InlineData("full_name && true")]
    [InlineData("1 || false")]
    public void Compile_LogicalOperators_RejectNonBooleanOperands(string source) {
        var tree = _compiler.Parse(source);

        Assert.Throws<ExpressionException>(() => _compiler.Compile<Student, bool>(tree));
    }

    [Theory]
    [InlineData("'name' in {'name': 'Alice'}", true)]
    [InlineData("'missing' in {'name': 'Alice'}", false)]
    public void Compile_InOperator_ChecksMapKeys(string source, bool expected) {
        var tree       = _compiler.Parse(source);
        var expression = _compiler.Compile<Student, bool>(tree);
        var func       = expression.Compile();

        Assert.Equal(expected, func(new()));
    }

    [Fact]
    public void Compile_SameTree_ReturnsCachedExpressionInstance() {
        var tree   = _compiler.Parse("1 < 2");
        var first  = _compiler.Compile<Student, bool>(tree);
        var second = _compiler.Compile<Student, bool>(tree);

        Assert.Same(first, second);
    }

    [Fact]
    public void Compile_DistinctSources_Keep_Separate_Predicates() {
        var first  = _compiler.Compile<Student, bool>(_compiler.Parse("1 < 2")).Compile();
        var second = _compiler.Compile<Student, bool>(_compiler.Parse("1 > 2")).Compile();

        Assert.True(first(new()));
        Assert.False(second(new()));
    }

    [Fact]
    public void Compile_CustomFunction_BindsAtCompileTime() {
        var options = new ExpressionCompileOptions { Functions = { ["startsWith"] = new(args => Expression.Call(args[0], nameof(string.StartsWith), null, args[1])) } };

        var tree       = _compiler.Parse("startsWith(full_name, 'Al')");
        var expression = _compiler.Compile<Student, bool>(tree, options);
        var func       = expression.Compile();

        Assert.True(func(new() { FullName  = "Alice" }));
        Assert.False(func(new() { FullName = "Bob" }));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public void Compile_Binds_A_Typed_Custom_Function_Once_Inside_A_Fallible_Predicate() {
        var bindings = 0;
        var options = new ExpressionCompileOptions {
            Functions = { ["is_alice"] = new(args => {
                bindings++;
                return Expression.Equal(args[0], Expression.Constant("Alice"));
            }) },
        };
        var tree = _compiler.Parse("is_alice(full_name) || score / 0 > 0");
        var predicate = _compiler.Compile<Student, bool>(tree, options).Compile();

        Assert.Equal(1, bindings);
        Assert.True(predicate(new() { FullName = "Alice" }));
        Assert.False(predicate(new() { FullName = "Bob" }));
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("true || evaluate_rhs()", true)]
    [InlineData("false && evaluate_rhs()", false)]
    public void A_Dominating_Left_Operand_Skips_A_Custom_Right_Operand(string source, bool expected) {
        var options = new ExpressionCompileOptions {
            Functions = { ["evaluate_rhs"] = new(_ => Expression.Throw(
                Expression.New(typeof(System.InvalidOperationException)), typeof(bool))) },
        };
        var tree = _compiler.Parse(source);

        Assert.Equal(expected, _compiler.Compile<Student, bool>(tree, options).Compile()(new()));
        Assert.Equal(expected, _compiler.Compile<IReadOnlyDictionary<string, object?>, object>(tree, options)
            .Compile()(new Dictionary<string, object?>()));
    }

    [Fact]
    public void Compile_CustomFunctionCacheKey_UsesFunctionIdentity() {
        var first  = new ExpressionCompileOptions { Functions = { ["classify"] = new(args => Expression.Call(args[0], nameof(string.StartsWith), null, args[1])) } };
        var second = new ExpressionCompileOptions { Functions = { ["classify"] = new(args => Expression.Call(args[0], nameof(string.EndsWith), null, args[1])) } };

        var tree       = _compiler.Parse("classify(full_name, 'ice')");
        var startsWith = _compiler.Compile<Student, bool>(tree, first).Compile();
        var endsWith   = _compiler.Compile<Student, bool>(tree, second).Compile();

        Assert.False(startsWith(new() { FullName = "Alice" }));
        Assert.True(endsWith(new() { FullName    = "Alice" }));
    }

    [Trait("Layer", "Unit")]
    [Fact]
    [Trait("Category", "Unit")]
    public void Compile_Source_Bound_Scalar_Result_Uses_Input_And_Options_Snapshot() {
        var options = new ExpressionCompileOptions();
        options.Functions["twice"] = new(args => Expression.Multiply(args[0], Expression.Constant(2L)));
        var published = options.Snapshot();
        options.Functions["twice"] = new(args => Expression.Multiply(args[0], Expression.Constant(3L)));
        var tree = _compiler.Parse("twice(score)");
        var original = _compiler.Compile<Student, long>(tree, published).Compile();
        var changed = _compiler.Compile<Student, long>(tree, options).Compile();

        Assert.Equal(42L, original(new() { Score = 21L }));
        Assert.Equal(14L, original(new() { Score = 7L }));
        Assert.Equal(63L, changed(new() { Score = 21L }));
    }


    #region Nested type: Student

    private sealed class Student
    {
        public string? FullName { get; set; }

        public bool Ready { get; set; }

        public bool Verified { get; set; }
        public long Score { get; set; }


        public long[] Scores { get; set; } = [];

        public int Age { get; set; }

        public int[] Ages { get; set; } = [];

        public List<IEnumerable<long>> Groups { get; set; } = [];

        public ArraySegment<long> Segment { get; set; }

        public Dictionary<string, string> Labels { get; set; } = [];
    }

    #endregion

    #region Nested type: StudentProfile

    private sealed class StudentProfile
    {
        public string? FullName { get; set; }
    }

    #endregion
}
