using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Schemata.Expressions.Skeleton.Tests;

public class ExpressionCacheShould
{
    [Fact]
    public void ExpressionCacheKey_ForEqualPartsFromDistinctInstances_IsEqualWithEqualHash() {
        var firstSource  = Copy("age = 18");
        var secondSource = Copy("age = 18");
        Assert.NotSame(firstSource, secondSource);

        var first = ExpressionCacheKey.Create(
            Copy("aip"), firstSource, typeof(Student), typeof(bool), Copy("functions:none"));
        var second = ExpressionCacheKey.Create(
            Copy("aip"), secondSource, typeof(Student), typeof(bool), Copy("functions:none"));

        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
    }

    [Theory]
    [MemberData(nameof(DifferingComponents))]
    public void ExpressionCacheKey_ForDifferingComponent_IsNotEqual(
        string language,
        string  source,
        Type    contextType,
        Type    resultType,
        string  options
    ) {
        var baseline = ExpressionCacheKey.Create("aip", "age = 18", typeof(Student), typeof(bool), "functions:none");
        var variant  = ExpressionCacheKey.Create(language, source, contextType, resultType, options);

        Assert.NotEqual(baseline, variant);
    }

    public static IEnumerable<object[]> DifferingComponents() {
        yield return ["cel", "age = 18", typeof(Student), typeof(bool), "functions:none"];
        yield return ["aip", "age = 19", typeof(Student), typeof(bool), "functions:none"];
        yield return ["aip", "age = 18", typeof(Teacher), typeof(bool), "functions:none"];
        yield return ["aip", "age = 18", typeof(Student), typeof(int), "functions:none"];
        yield return ["aip", "age = 18", typeof(Student), typeof(bool), "functions:all"];
    }

    [Fact]
    public async Task ExpressionCache_ConcurrentReadsAndWrites_ReturnSingleInstanceSafely() {
        var prefix = $"concurrent-{Guid.NewGuid():N}-";
        var factoryCalls = new ConcurrentDictionary<int, int>();

        var tasks = Enumerable.Range(0, 16).Select(worker => Task.Run(() => {
            for (var i = 0; i < 64; i++) {
                var slot = i % 16;
                var key = ExpressionCacheKey.Create("test", prefix + slot, typeof(Student), typeof(bool), null);
                var expr = ExpressionCache.GetOrAddExpression<Student, bool>(key, () => {
                    factoryCalls.AddOrUpdate(slot, 1, (_, c) => c + 1);
                    return s => s.Age == slot;
                });
                var del = ExpressionCache.GetOrAddDelegate(expr);
                Assert.True(del(new Student { Age = slot }));
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        for (var slot = 0; slot < 16; slot++) {
            var key = ExpressionCacheKey.Create("test", prefix + slot, typeof(Student), typeof(bool), null);
            var first = ExpressionCache.GetOrAddExpression<Student, bool>(key, () => throw new InvalidOperationException("Unexpected miss"));
            var second = ExpressionCache.GetOrAddExpression<Student, bool>(key, () => throw new InvalidOperationException("Unexpected miss"));
            Assert.Same(first, second);
        }
    }

    [Fact]
    public void ExpressionCache_ExceedingCapacity_EvictsLeastRecentlyUsedEntries() {
        var prefix = $"evict-{Guid.NewGuid():N}-";
        var hotKey = ExpressionCacheKey.Create("test", prefix + "hot", null, null, null);
        var coldKey = ExpressionCacheKey.Create("test", prefix + "cold", null, null, null);

        var hotHits = 0;
        var coldHits = 0;
        var hotTree = ExpressionCache.GetOrAddTree(hotKey, () => {
            hotHits++;
            return new TestTree("hot");
        });
        _ = ExpressionCache.GetOrAddTree(coldKey, () => {
            coldHits++;
            return new TestTree("cold");
        });

        // Fill capacity (500) while keeping hotKey touched after coldKey.
        for (var i = 0; i < 500; i++) {
            if (i == 250) {
                Assert.Same(hotTree, ExpressionCache.GetOrAddTree(hotKey, () => new TestTree("hot-rebuilt")));
            }
            var filler = ExpressionCacheKey.Create("test", prefix + "fill-" + i, null, null, null);
            _ = ExpressionCache.GetOrAddTree(filler, () => new TestTree("fill-" + i));
        }

        // coldKey must have been evicted while hotKey was touched mid-sweep and stays cached.
        var rebuiltCold = ExpressionCache.GetOrAddTree(coldKey, () => {
            coldHits++;
            return new TestTree("cold-rebuilt");
        });
        Assert.Equal(2, coldHits);
        Assert.Equal("cold-rebuilt", ((TestTree)rebuiltCold).Label);

        var stillHot = ExpressionCache.GetOrAddTree(hotKey, () => {
            hotHits++;
            return new TestTree("hot-rebuilt");
        });
        Assert.Equal(1, hotHits);
        Assert.Same(hotTree, stillHot);
    }

    private static string Copy(string value) {
        var builder = new StringBuilder(value.Length + 1);
        builder.Append(value).Append(' ');
        return builder.ToString(0, value.Length);
    }

    private sealed class TestTree(string label) : IExpressionTree
    {
        public string Language => "test";

        public string Label { get; } = label;
    }


    #region Nested types: Student, Teacher

    private sealed class Student
    {
        public int Age { get; set; }
    }

    private sealed class Teacher
    {
        public string? Name { get; set; }
    }

    #endregion
}
