using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Schemata.Expressions.Aip.Expressions;
using Schemata.Expressions.Skeleton;
using Xunit;

namespace Schemata.Expressions.Aip.Integration.Tests;

public sealed class ParsedArtifactIsolationShould
{
    private const string Source = "age = 18 AND startsWith(full_name, 'Al')";

    [Fact]
    public void Consumer_Writes_Cannot_Change_Parsed_Filter_Collections() {
        const string source = "profile.age = 18 AND text.startsWith(profile.full_name, 'Al')";
        var compiler = new AipCompiler();
        var filter = Assert.IsType<Filter>(compiler.Parse(source));
        var sequence = filter.Sequences[0];
        var factor = sequence.Factors[0];
        var term = factor.Terms[0];
        var member = Assert.IsType<Member>(Assert.IsType<Restriction>(term.Simple).Comparable);
        var otherSequence = filter.Sequences[1];
        var otherFactor = otherSequence.Factors[0];
        var otherTerm = otherFactor.Terms[0];
        var function = Assert.IsType<Function>(Assert.IsType<Restriction>(otherTerm.Simple).Comparable);
        var argument = Assert.IsType<Member>(function.Args[0]);

        RejectWrites(filter.Sequences, otherSequence);
        RejectWrites(sequence.Factors, otherFactor);
        RejectWrites(factor.Terms, otherTerm);
        RejectWrites(member.Fields, Assert.Single(argument.Fields));
        Assert.Single(function.Member.Fields);
        RejectWrites(function.Member.Fields, Assert.Single(member.Fields));
        RejectWrites(function.Args, function.Args[1]);

        var another = new AipCompiler();
        var read = Assert.IsType<Filter>(another.Parse(source));
        Assert.Equal(source, read.Source);
        var matches = another.Compile<ProfileRow, bool>(read, Options("text.startsWith")).Compile();
        Assert.True(matches(new(new(18, "Alice"))));
        Assert.False(matches(new(new(18, "Bob"))));
        Assert.False(matches(new(new(19, "Alice"))));
    }

    [Fact]
    public void Parallel_Consumers_Keep_The_Parsed_Filter_Semantics() {
        var compiler = new AipCompiler();
        var options = Options("startsWith");
        Parallel.For(0, 32, _ => {
            var tree = compiler.Parse(Source);
            var matches = compiler.Compile<Row, bool>(tree, options).Compile();
            Assert.True(matches(new(18, "Alice")));
            Assert.False(matches(new(18, "Bob")));
        });
    }

    private static ExpressionCompileOptions Options(string name) => new() {
        Functions = { [name] = new(args => Expression.Call(args[0], nameof(string.StartsWith), null, args[1])) },
    };

    private static void RejectWrites<T>(IReadOnlyList<T> items, T replacement) {
        if (items is IList<T> list) {
            Assert.Throws<NotSupportedException>(() => list[0] = replacement);
            Assert.Throws<NotSupportedException>(list.Clear);
        }
        if (items is IList untyped) {
            Assert.Throws<NotSupportedException>(() => untyped[0] = replacement);
            Assert.Throws<NotSupportedException>(untyped.Clear);
        }
    }

    private sealed record Row(int Age, string FullName);
    private sealed record ProfileRow(Row Profile);
}
