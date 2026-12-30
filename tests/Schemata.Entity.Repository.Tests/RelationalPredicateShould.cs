using System;
using System.Linq;
using System.Linq.Expressions;
using Schemata.Entity.Repository;
using Xunit;

namespace Schemata.Entity.Repository.Tests;

public sealed class RelationalPredicateShould
{
    private static readonly Guid Key = new("390dbe2e-4078-41c8-9d0f-df05b0414d0d");
    private static readonly DateTime Instant = new(2026, 12, 9, 17, 30, 0, DateTimeKind.Utc);

    [Fact]
    [Trait("Layer", "Unit")]
    public void Built_In_Equality_And_Inequality_Preserve_Lifted_Selection() {
        var rows = new[] {
            new Row(1, Key, Instant, new DateTimeOffset(Instant), 1.230m),
            new Row(2, null, null, null, null),
            new Row(3, Guid.Empty, Instant.AddTicks(1), new DateTimeOffset(Instant.AddTicks(1)), 1.24m),
            new Row(4, Key, Instant, new DateTimeOffset(Instant).ToOffset(TimeSpan.FromHours(2)), 1.23m),
        };
        var key = Expression.Constant(Key);
        var date = Expression.Constant(Instant);
        var stamped = Expression.Constant(new DateTimeOffset(Instant));
        var amount = Expression.Constant(1.23m);

        Assert.Equal(new[] { 1, 4 }, Select(nameof(Row.Key), key, ExpressionType.Equal));
        Assert.Equal(new[] { 2, 3 }, Select(nameof(Row.Key), key, ExpressionType.NotEqual));
        Assert.Equal(new[] { 1, 4 }, Select(nameof(Row.Date), date, ExpressionType.Equal));
        Assert.Equal(new[] { 2, 3 }, Select(nameof(Row.Date), date, ExpressionType.NotEqual));
        Assert.Equal(new[] { 1, 4 }, Select(nameof(Row.Stamp), stamped, ExpressionType.Equal));
        Assert.Equal(new[] { 2, 3 }, Select(nameof(Row.Stamp), stamped, ExpressionType.NotEqual));
        Assert.Equal(new[] { 1, 4 }, Select(nameof(Row.Amount), amount, ExpressionType.Equal));
        Assert.Equal(new[] { 2, 3 }, Select(nameof(Row.Amount), amount, ExpressionType.NotEqual));

        int[] Select(string member, Expression constant, ExpressionType operation) {
            var row = Expression.Parameter(typeof(Row));
            var field = Expression.Property(row, member);
            var predicate = Expression.Lambda<Func<Row, bool>>(
                Expression.MakeBinary(operation, field, Expression.Convert(constant, field.Type)), row);
            var prepared = RelationalPredicate.Prepare<Row, Row>(predicate, null, _ => new(true, true, 4, 2));
            Assert.NotNull(prepared);
            return rows.Where(prepared.Compile()).Select(value => value.Id).ToArray();
        }
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData(12345, 1000)]
    [InlineData(12345, 100)]
    public void Rejects_Decimal_Constants_That_Do_Not_Fit_The_Column(int numerator, int denominator) {
        var row = Expression.Parameter(typeof(Row));
        var equal = Expression.Equal(Expression.Property(row, nameof(Row.Amount)),
            Expression.Convert(Expression.Constant((decimal)numerator / denominator), typeof(decimal?)));
        var predicate = Expression.Lambda<Func<Row, bool>>(equal, row);

        Assert.Null(RelationalPredicate.Prepare<Row, Row>(predicate, null, _ => new(true, true, 4, 2)));
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData(0, 0)]
    [InlineData(29, 0)]
    [InlineData(4, -1)]
    [InlineData(4, 5)]
    public void Rejects_Invalid_Decimal_Facets_For_Literals_And_Column_Pairs(int precision, int scale) {
        Expression<Func<DecimalPair, bool>> literal = row => row.Left == 0m;
        Expression<Func<DecimalPair, bool>> pair = row => row.Left == row.Right;

        Assert.Null(RelationalPredicate.Prepare<DecimalPair, DecimalPair>(literal, null, _ => new(false, true, precision, scale)));
        Assert.Null(RelationalPredicate.Prepare<DecimalPair, DecimalPair>(pair, null, _ => new(false, true, precision, scale)));
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData(5, 2)]
    [InlineData(4, 3)]
    public void Rejects_Comparisons_Between_Decimal_Columns_With_Different_Facets(int precision, int scale) {
        Expression<Func<DecimalPair, bool>> pair = row => row.Left == row.Right;

        Assert.Null(RelationalPredicate.Prepare<DecimalPair, DecimalPair>(pair, null,
            member => member.Name == nameof(DecimalPair.Left) ? new(false, true, 4, 2) : new(false, true, precision, scale)));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public void Equal_Decimal_Facets_Preserve_Column_Pair_Selection() {
        Expression<Func<DecimalPair, bool>> pair = row => row.Left == row.Right;
        var prepared = RelationalPredicate.Prepare<DecimalPair, DecimalPair>(pair, null, _ => new(false, true, 28, 28));

        Assert.NotNull(prepared);
        var matches = prepared.Compile();
        Assert.True(matches(new(0.123m, 0.1230m)));
        Assert.False(matches(new(0.123m, 0.124m)));
    }

    private sealed record DecimalPair(decimal Left, decimal Right);

    private sealed record Row(int Id, Guid? Key, DateTime? Date, DateTimeOffset? Stamp, decimal? Amount);
}
