using System.Collections.Generic;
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
    public void Compile_DistinctSources_ReturnSeparateExpressionInstances() {
        var first  = _compiler.Compile<Student, bool>(_compiler.Parse("1 < 2"));
        var second = _compiler.Compile<Student, bool>(_compiler.Parse("1 > 2"));

        Assert.NotSame(first, second);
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
