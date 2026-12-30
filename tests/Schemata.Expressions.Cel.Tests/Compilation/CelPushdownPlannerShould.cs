using System.Collections.Generic;
using System.Linq.Expressions;
using Schemata.Expressions.Cel.Expressions;
using Schemata.Expressions.Skeleton;
using Xunit;

namespace Schemata.Expressions.Cel.Tests.Compilation;

public class CelPushdownPlannerShould
{
    private readonly CelCompiler        _compiler = new();
    private readonly CelPushdownPlanner _planner  = new();

    [Fact]
    public void Push_Whole_When_All_Flat_Comparisons_And_Logical_Operators() {
        var plan = Plan("age >= 18 && status == 'active' || score < 100");

        Assert.True(plan.HasPushed);
        Assert.False(plan.HasResidual);
    }

    [Fact]
    public void Keep_Residual_When_Regex_Match() {
        var plan = Plan("name.matches('^a')");

        Assert.False(plan.HasPushed);
        Assert.True(plan.HasResidual);
    }

    [Fact]
    public void Keep_Residual_When_Macro_Present() {
        var plan = Plan("tags.exists(x, x == 1)");

        Assert.False(plan.HasPushed);
        Assert.True(plan.HasResidual);
    }

    [Fact]
    public void Keep_Residual_When_Navigation_Chain() {
        var plan = Plan("customer.name == 'x'");

        Assert.False(plan.HasPushed);
        Assert.True(plan.HasResidual);
    }

    [Theory]
    [InlineData("discount / 2 > 10")]
    [InlineData("discount % 2 == 0")]
    public void Push_DivisionAndModulo_WhenArithmeticEnabled(string source) {
        var plan = Plan(source);

        Assert.True(plan.HasPushed);
        Assert.False(plan.HasResidual);
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("discount / 2 > 10", ExpressionType.Divide, 22L, 20L)]
    [InlineData("discount % 2 > 0", ExpressionType.Modulo, 21L, 20L)]
    public void Compile_Pushed_Safe_Arithmetic_As_A_Typed_Comparison(
        string source, ExpressionType operation, long match, long miss
    ) {
        var tree = _compiler.Parse(source);
        var plan = _planner.Plan(tree, ExpressionCapabilities.Relational, typeof(Row));
        Assert.NotNull(plan.Pushed);

        var predicate = _compiler.Compile<Row, bool>(plan.Pushed);
        var comparison = Assert.IsAssignableFrom<BinaryExpression>(predicate.Body);
        Assert.Equal(ExpressionType.GreaterThan, comparison.NodeType);
        var arithmetic = Assert.IsAssignableFrom<BinaryExpression>(comparison.Left);
        Assert.Equal(operation, arithmetic.NodeType);
        Assert.Equal(typeof(long), arithmetic.Type);

        var evaluate = predicate.Compile();
        Assert.True(evaluate(new() { Discount = match }));
        Assert.False(evaluate(new() { Discount = miss }));
    }

    [Theory]
    [InlineData("discount + 2 > 10")]
    [InlineData("discount - 2 > 10")]
    [InlineData("discount * 2 > 10")]
    public void Keep_Residual_WhenArithmeticRequiresCheckedOverflow(string source) {
        var plan = Plan(source);

        Assert.False(plan.HasPushed);
        Assert.True(plan.HasResidual);
    }

    [Theory]
    [InlineData("[1, 2] == [1, 2]")]
    [InlineData("{'a': 1} != {'a': 2}")]
    public void Keep_Residual_WhenEqualityRequiresStructuralComparison(string source) {
        var plan = Plan(source);

        Assert.False(plan.HasPushed);
        Assert.True(plan.HasResidual);
    }

    [Fact]
    public void Keep_Residual_When_Arithmetic_Disabled() {
        var plan = _planner.Plan(_compiler.Parse("discount / 2 > 10"),
                                 new() { Arithmetic = false }, typeof(object));

        Assert.False(plan.HasPushed);
        Assert.True(plan.HasResidual);
    }

    [Fact]
    public void Push_Presence_When_Has_Flat_Field() {
        var plan = Plan("has(email)");

        Assert.True(plan.HasPushed);
        Assert.False(plan.HasResidual);
    }

    [Fact]
    public void Keep_Residual_When_Conjunction_And_Logical_Disabled() {
        var plan = _planner.Plan(_compiler.Parse("status == 'a' && active == true"),
                                 new() { Logical = false }, typeof(object));

        Assert.False(plan.HasPushed);
        Assert.True(plan.HasResidual);
    }

    [Fact]
    public void Split_Pushes_Flat_Conjunct_And_Residuals_Navigation() {
        var plan = Plan("age == 1 && customer.name == 'x'");

        Assert.True(plan.HasPushed);
        Assert.True(plan.HasResidual);
    }

    [Fact]
    public void Residuals_Whole_When_Single_Navigation() {
        var plan = Plan("customer.name == 'x'");

        Assert.False(plan.HasPushed);
        Assert.True(plan.HasResidual);
    }

    [Fact]
    public void Residuals_Whole_When_Disjunction_Mixes_Pushable_And_Residual() {
        var plan = Plan("age == 1 || customer.name == 'x'");

        Assert.False(plan.HasPushed);
        Assert.True(plan.HasResidual);
    }

    [Fact]
    public void Split_Compiles_To_Different_Predicates_For_The_Two_Stages() {
        var plan = _planner.Plan(_compiler.Parse("age == 1 && customer.name == 'x'"), ExpressionCapabilities.Relational, typeof(Row));
        var pushedTree = Assert.IsAssignableFrom<CelNode>(plan.Pushed);
        var residualTree = Assert.IsAssignableFrom<CelNode>(plan.Residual);
        Assert.False(string.IsNullOrWhiteSpace(pushedTree.Source));
        Assert.False(string.IsNullOrWhiteSpace(residualTree.Source));
        Assert.NotEqual(pushedTree.Source, residualTree.Source);
        var pushed = _compiler.Compile<Row, bool>(pushedTree).Compile();
        var residual = _compiler.Compile<Row, bool>(residualTree).Compile();

        var onlyPushed = new Row { Age = 1, Customer = new("y") };
        var onlyResidual = new Row { Age = 2, Customer = new("x") };
        Assert.True(pushed(onlyPushed));
        Assert.False(residual(onlyPushed));
        Assert.False(pushed(onlyResidual));
        Assert.True(residual(onlyResidual));
    }

    [Theory]
    [InlineData("tags == other_tags")]
    [InlineData("tags == ['a']")]
    public void Structural_Equality_Remains_Local_While_Scalar_Conjunct_Pushes(string equality) {
        var plan = _planner.Plan(_compiler.Parse("age > 18 && " + equality), ExpressionCapabilities.Relational, typeof(Row));
        Assert.NotNull(plan.Pushed);
        Assert.NotNull(plan.Residual);
        var pushed = _compiler.Compile<Row, bool>(plan.Pushed).Compile();
        var residual = _compiler.Compile<Row, bool>(plan.Residual).Compile();
        var rows = new[] {
            new Row { Age = 20, Tags = ["a"], OtherTags = ["a"] },
            new Row { Age = 20, Tags = ["b"], OtherTags = ["a"] },
            new Row { Age = 10, Tags = ["a"], OtherTags = ["a"] },
        };
        Assert.Single(rows, row => pushed(row) && residual(row));
        Assert.True(pushed(rows[0]) && residual(rows[0]));
    }

    [Fact]
    public void Inherited_Collection_Property_Takes_Precedence_Over_Hiding_Scalar_Field() {
        var tree = _compiler.Parse("tags == other_tags");
        var plan = _planner.Plan(tree, ExpressionCapabilities.Relational, typeof(ShadowedRow));

        Assert.Null(plan.Pushed);
        Assert.NotNull(plan.Residual);
        var predicate = _compiler.Compile<ShadowedRow, bool>(plan.Residual).Compile();
        Assert.True(predicate(new ShadowedRow { OtherTags = ["a"] }));
        Assert.False(predicate(new ShadowedRow { OtherTags = ["b"] }));
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("customer.name == 'x'")]
    [InlineData("customer.name == 'x' || age > 10")]
    [InlineData("!(customer.name == 'x') || age > 10")]
    public void Residual_Nullable_Predicate_Guards_Without_Throwing(string source) {
        var plan = _planner.Plan(_compiler.Parse(source), ExpressionCapabilities.Relational, typeof(Row));
        var residualNode = Assert.IsAssignableFrom<CelNode>(plan.Residual ?? plan.Pushed);
        var expression = _compiler.Compile<Row, bool>(residualNode);
        var scanner = new ExceptionControlFlowScanner();
        scanner.Visit(expression);

        Assert.False(scanner.HasTry);
        Assert.False(scanner.HasThrow);

        var predicate = expression.Compile();
        Assert.Equal(source.Contains("age > 10"), predicate(new() { Age = 20, Customer = null }));
        Assert.False(predicate(new() { Age = 5, Customer = null }));
        Assert.Equal(!source.StartsWith("!"), predicate(new() { Age = 5, Customer = new("x") }));
    }

    private sealed class ExceptionControlFlowScanner : ExpressionVisitor
    {
        public bool HasTry { get; private set; }
        public bool HasThrow { get; private set; }

        protected override Expression VisitTry(TryExpression node) {
            HasTry = true;
            return base.VisitTry(node);
        }

        protected override Expression VisitUnary(UnaryExpression node) {
            if (node.NodeType == ExpressionType.Throw) {
                HasThrow = true;
            }

            return base.VisitUnary(node);
        }
    }

    private class BaseRow {
        public List<string> Tags { get; } = ["a"];
    }

    private sealed class ShadowedRow : BaseRow {
        public new string Tags = "scalar";
        public List<string> OtherTags { get; init; } = [];
    }

    private sealed record Customer(string Name);

    private sealed class Row {
        public int Age { get; init; }
        public Customer? Customer { get; init; }
        public long Discount { get; init; }
        public List<string> Tags { get; init; } = [];
        public List<string> OtherTags { get; init; } = [];
    }

    private ExpressionPushdownPlan Plan(string source) {
        return _planner.Plan(_compiler.Parse(source), ExpressionCapabilities.Relational, typeof(object));
    }
}
