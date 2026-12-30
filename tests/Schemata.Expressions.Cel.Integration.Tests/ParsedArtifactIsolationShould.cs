using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Schemata.Expressions.Cel.Expressions;
using Xunit;

namespace Schemata.Expressions.Cel.Integration.Tests;

public sealed class ParsedArtifactIsolationShould
{
    [Fact]
    public async Task Parser_Owned_Collections_Cannot_Change_Another_Evaluation() {
        const string source = """size([1, 2]) + {"value": 3}["value"] + ([4].exists(x, x == 4) ? 10 : 0)""";
        var compiler = new CelCompiler();
        var tree = Assert.IsType<CelBinary>(compiler.Parse(source));
        var addition = Assert.IsType<CelBinary>(tree.Left);
        var call = Assert.IsType<CelCall>(addition.Left);
        var list = Assert.IsType<CelList>(Assert.Single(call.Args));
        var map = Assert.IsType<CelMap>(Assert.IsType<CelIndex>(addition.Right).Target);
        var member = Assert.IsType<CelMemberCall>(Assert.IsType<CelConditional>(tree.Right).Condition);
        var existing = compiler.Compile<Dictionary<string, object?>, long>(tree).Compile();

        RejectReplacement(call.Args, new CelList([]));
        RejectReplacement(list.Items, new CelConstant(99L));
        RejectReplacement(map.Entries, new(new CelConstant("value"), new CelConstant(99L)));
        RejectReplacement(member.Args, new CelIdentifier("wrong"));

        var evaluations = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => {
            var reader = new CelCompiler();
            return reader.Compile<Dictionary<string, object?>, long>(reader.Parse(source)).Compile()(new());
        })));
        Assert.All(evaluations, result => Assert.Equal(15L, result));
        Assert.Equal(15L, existing(new()));
    }

    [Fact]
    public void Parsed_Bytes_Stay_Stable_Across_Tree_And_Delegate_Consumers() {
        Check(new Row());
        Check(new object());

        static void Check<T>(T input) {
            const string source = "b\"ok\"";
            var compiler = new CelCompiler();
            var tree = Assert.IsType<CelConstant>(compiler.Parse(source));
            var evaluate = compiler.Compile<T, byte[]>(tree).Compile();
            Assert.IsType<byte[]>(tree.Value)[0] = 0;
            evaluate(input)[1] = 0;

            Assert.Equal(new byte[] { 111, 107 }, evaluate(input));
            var another = new CelCompiler();
            Assert.Equal(new byte[] { 111, 107 }, another.Compile<T, byte[]>(another.Parse(source)).Compile()(input));
        }
    }

    private sealed class Row;

    private static void RejectReplacement<T>(IReadOnlyList<T> values, T replacement) {
        if (values is IList<T> list) {
            Assert.Throws<NotSupportedException>(() => list[0] = replacement);
        }
    }
}
