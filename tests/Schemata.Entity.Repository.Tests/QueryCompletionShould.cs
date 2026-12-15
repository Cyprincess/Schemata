using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Moq.Protected;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.Repository.Advisors;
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

    [Fact]
    public async Task Count_Returns_The_Advised_Result_And_Completes_Both_Stages_In_Order() {
        var order = new List<(string Stage, int Result)>();
        var services = new ServiceCollection();
        AddCleanup(services, ctx => order.Add(("query", ctx.Result)));
        var advisor = new Mock<IRepositoryResultAdvisor<Student, Student, int>>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<QueryContext<Student, Student, int>>(), It.IsAny<CancellationToken>()))
               .Returns((AdviceContext _, QueryContext<Student, Student, int> ctx, CancellationToken _) => {
                    ctx.Result *= 2;
                    ctx.OnCompleted(completed => order.Add(("result", completed.Result)));
                    return Task.FromResult(AdviseResult.Continue);
                });
        services.AddSingleton(advisor.Object);
        await using var provider = services.BuildServiceProvider();
        await using var repository = CreateRepository(provider, (query, _) => Task.FromResult(query.Count()));

        Assert.Equal(6, await repository.CountAsync<Student>(q => q));
        Assert.Equal(new[] { ("query", 6), ("result", 6) }, order);
    }

    [Fact]
    public async Task Count_Releases_Advisor_State_And_Preserves_The_Query_Cancellation() {
        using var source = new CancellationTokenSource();
        var completions = 0;
        var services = new ServiceCollection();
        AddCleanup(services, _ => completions++);
        await using var provider = services.BuildServiceProvider();
        await using var repository = CreateRepository(provider, (_, ct) => {
            source.Cancel();
            return Task.FromCanceled<int>(ct);
        });

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repository.CountAsync<Student>(q => q, source.Token).AsTask());

        Assert.Equal(source.Token, error.CancellationToken);
        Assert.Equal(1, completions);
    }

    private static QueryContext<Student, Student, int> CreateQuery() =>
        new(Mock.Of<IRepository<Student>>(), QueryOperation.Count, Array.Empty<Student>().AsQueryable());

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FailCleanup(Exception error) => throw error;

    private static void AddCleanup(IServiceCollection services, Action<QueryContext<Student, Student, int>> cleanup) {
        var advisor = new Mock<IRepositoryQueryAdvisor<Student, Student, int>>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<QueryContext<Student, Student, int>>(), It.IsAny<CancellationToken>()))
               .Returns((AdviceContext _, QueryContext<Student, Student, int> ctx, CancellationToken _) => {
                    ctx.OnCompleted(cleanup);
                    return Task.FromResult(AdviseResult.Continue);
                });
        services.AddSingleton(advisor.Object);
    }

    private static RepositoryBase<Student> CreateRepository(IServiceProvider services, Func<IQueryable<Student>, CancellationToken, Task<int>> count) {
        var repository = new Mock<RepositoryBase<Student>>(services) { CallBase = true };
        repository.Protected().Setup<IQueryable<Student>>("AsQueryable")
                  .Returns(new[] { new Student(), new Student(), new Student() }.AsQueryable());
        repository.Protected().Setup<Task<int>>(nameof(RepositoryBase<Student>.CountAsync), [typeof(Student)], true,
                      ItExpr.IsAny<IQueryable<Student>>(), ItExpr.IsAny<CancellationToken>())
                  .Returns(count);
        return repository.Object;
    }
}
