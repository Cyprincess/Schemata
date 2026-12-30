using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Moq;
using Schemata.Entity.Repository.Tests.Fixtures;
using Xunit;

namespace Schemata.Entity.Repository.Tests;

[Trait("Layer", "Unit")]
public class QueryCompletionShould
{
    [Fact]
    public void Dispose_Runs_All_Callbacks_Once_In_Registration_Order_And_Aggregates_Failures() {
        var query = CreateQuery();
        var order = new List<int>();
        var first = new InvalidOperationException();
        var last  = new FormatException();

        Action<QueryContext<Student, Student, int>> cleanup = _ => {
            order.Add(1);
            throw first;
        };
        cleanup += _ => order.Add(2);
        query.OnCompleted(cleanup);
        query.OnCompleted(_ => {
            order.Add(3);
            throw last;
        });

        var error = Assert.Throws<AggregateException>(query.Dispose);
        query.Dispose();

        Assert.Equal(new[] { 1, 2, 3 }, order);
        Assert.Collection(error.InnerExceptions,
            failure => Assert.Same(first, failure),
            failure => Assert.Same(last, failure));
    }

    [Fact]
    public void Dispose_Preserves_A_Lone_Cleanup_Failure_And_Its_Throw_Site() {
        var query   = CreateQuery();
        var failure = new FormatException();
        var cleaned = false;
        query.OnCompleted(_ => FailCleanup(failure));
        query.OnCompleted(_ => cleaned = true);

        var error = Assert.Throws<FormatException>(query.Dispose);

        Assert.True(cleaned);
        Assert.Same(failure, error);
        Assert.Contains(nameof(FailCleanup), error.StackTrace ?? string.Empty);
    }

    private static QueryContext<Student, Student, int> CreateQuery() =>
        new(Mock.Of<IRepository<Student>>(), QueryOperation.Count, Array.Empty<Student>().AsQueryable());

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FailCleanup(Exception error) => throw error;
}
