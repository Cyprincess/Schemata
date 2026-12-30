using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Moq.Protected;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.Cache.Advisors;
using Schemata.Entity.Cache.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Tests.Shared.EntityCache;
using Xunit;

namespace Schemata.Entity.Cache.Integration.Tests;

[Trait("Layer", "Integration")]
public class QueryCacheCompletionShould
{
    [Theory]
    [InlineData(AdviseResult.Continue)]
    [InlineData(AdviseResult.Block)]
    [InlineData(AdviseResult.Handle)]
    public async Task Captured_Miss_Is_Released_After_An_Earlier_Cleanup_Fails(AdviseResult outcome) {
        using var cache = new QueryCacheTestContext();
        var services = new ServiceCollection();
        services.AddSingleton(cache.Cache.Object);
        new SchemataRepositoryBuilder(services).UseQueryCache();

        var cleanup        = new InvalidOperationException();
        var laterCleanup   = new NotSupportedException();
        var queryFailure   = new FormatException();
        var providerCalls  = 0;
        QueryContext<Student, Student, int>? captured = null;
        services.AddSingleton(CreateAdvisor(AdviceQueryCache.DefaultOrder - 1, (_, context) => {
            context.OnCompleted(_ => throw cleanup);
            return AdviseResult.Continue;
        }));
        services.AddSingleton(CreateAdvisor(AdviceQueryCache.DefaultOrder + 1, (advice, context) => {
            var captures = advice.ServiceProvider.GetRequiredService<QueryCacheContext>();
            Assert.True(captures.TryGetKey(context, out _));
            captured = context;
            if (outcome == AdviseResult.Continue) {
                context.OnCompleted(_ => throw laterCleanup);
            }

            return outcome;
        }));

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var repository = new Mock<RepositoryBase<Student>>(scope.ServiceProvider) { CallBase = true };
        repository.As<IQueryCacheKeyProvider>()
                  .Setup(p => p.GetQueryCacheKey(It.IsAny<IQueryable<Student>>()))
                  .Returns("students");
        repository.Protected().Setup<IQueryable<Student>>("AsQueryable")
                  .Returns(Array.Empty<Student>().AsQueryable());
        repository.Protected().Setup<Task<int>>(nameof(RepositoryBase<Student>.CountAsync), [typeof(Student)], true,
                      ItExpr.IsAny<IQueryable<Student>>(), ItExpr.IsAny<CancellationToken>())
                  .Returns(() => {
                      providerCalls++;
                      return Task.FromException<int>(queryFailure);
                  });
        await using var queries = repository.Object;

        var error = await Record.ExceptionAsync(() => queries.CountAsync<Student>(q => q).AsTask());

        var completed = Assert.IsType<QueryContext<Student, Student, int>>(captured);
        Assert.False(scope.ServiceProvider.GetRequiredService<QueryCacheContext>().TryGetKey(completed, out _));
        if (outcome == AdviseResult.Continue) {
            Assert.Equal(1, providerCalls);
            Assert.Collection(Assert.IsType<AggregateException>(error).InnerExceptions,
                failure => Assert.Same(queryFailure, failure),
                failure => Assert.Same(cleanup, failure),
                failure => Assert.Same(laterCleanup, failure));
        } else {
            Assert.Equal(0, providerCalls);
            Assert.Same(cleanup, Assert.IsType<InvalidOperationException>(error));
        }
    }

    private static IRepositoryQueryAdvisor<Student, Student, int> CreateAdvisor(
        int order, Func<AdviceContext, QueryContext<Student, Student, int>, AdviseResult> advise
    ) {
        var advisor = new Mock<IRepositoryQueryAdvisor<Student, Student, int>>();
        advisor.SetupGet(a => a.Order).Returns(order);
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<QueryContext<Student, Student, int>>(), It.IsAny<CancellationToken>()))
               .Returns((AdviceContext context, QueryContext<Student, Student, int> query, CancellationToken _) => Task.FromResult(advise(context, query)));
        return advisor.Object;
    }
}
