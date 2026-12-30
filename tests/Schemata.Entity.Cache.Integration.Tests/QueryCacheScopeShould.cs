using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.Cache.Advisors;
using Schemata.Entity.Cache.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Tests.Shared.EntityCache;
using Xunit;

namespace Schemata.Entity.Cache.Integration.Tests;

[Trait("Layer", "Integration")]
public class QueryCacheScopeShould
{
    [Fact]
    public async Task QueryCacheContext_Is_Scoped_And_Isolated_Across_Concurrent_Scopes() {
        using var context = new QueryCacheTestContext();
        var services = new ServiceCollection();
        services.AddSingleton(context.Cache.Object);
        new SchemataRepositoryBuilder(services).UseQueryCache();
        await using var root = services.BuildServiceProvider();

        await using var scopeA = root.CreateAsyncScope();
        await using var scopeB = root.CreateAsyncScope();

        var ctxA = scopeA.ServiceProvider.GetRequiredService<QueryCacheContext>();
        var ctxB = scopeB.ServiceProvider.GetRequiredService<QueryCacheContext>();

        var query = context.Query<int>(QueryOperation.Count);
        var adviceA = new AdviceContext(scopeA.ServiceProvider);
        var adviceB = new AdviceContext(scopeB.ServiceProvider);

        var readAdvisor = scopeA.ServiceProvider.GetServices<IRepositoryQueryAdvisor<Student, Student, int>>()
            .OfType<AdviceQueryCache<Student, Student, int>>()
            .Single();
        var fillAdvisor = scopeB.ServiceProvider.GetServices<IRepositoryResultAdvisor<Student, Student, int>>()
            .OfType<AdviceResultCache<Student, Student, int>>()
            .Single();

        Assert.Equal(AdviseResult.Continue, await readAdvisor.AdviseAsync(adviceA, query));
        Assert.True(ctxA.TryGetKey(query, out _));
        Assert.False(ctxB.TryGetKey(query, out _));

        // Scope B never captured a key for this QueryContext instance, so Fill in Scope B must not write.
        query.Result = 42;
        await fillAdvisor.AdviseAsync(adviceB, query);
        Assert.Equal(AdviseResult.Continue, await readAdvisor.AdviseAsync(adviceB, context.Query<int>(QueryOperation.Count)));

        // Scope A has its captured key and persists its own result.
        await fillAdvisor.AdviseAsync(adviceA, query);
        var hitInB = context.Query<int>(QueryOperation.Count);
        Assert.Equal(AdviseResult.Handle, await readAdvisor.AdviseAsync(adviceB, hitInB));
        Assert.Equal(42, hitInB.Result);
    }

    [Fact]
    public async Task Join_Between_Read_And_Fill_Preserves_PreTransaction_Result() {
        using var cache = new QueryCacheTestContext();
        using var services = new ServiceCollection().BuildServiceProvider();
        var repository = new Mock<RepositoryBase<Student>>(services) { CallBase = true };
        repository.As<IQueryCacheKeyProvider>()
            .Setup(provider => provider.GetQueryCacheKey(It.IsAny<IQueryable<Student>>()))
            .Returns("students");
        var query = cache.Query<Student>(QueryOperation.FirstOrDefault, repository.Object);
        Assert.Equal(AdviseResult.Continue, await cache.Read(query));

        var original = cache.Query<Student>(QueryOperation.FirstOrDefault);
        Assert.Equal(AdviseResult.Continue, await cache.Read(original));
        await cache.Fill(original, new Student { FullName = "Original" });

        var warm = cache.Query<Student>(QueryOperation.FirstOrDefault, repository.Object);
        Assert.Equal(AdviseResult.Handle, await cache.Read(warm));
        Assert.Equal("Original", warm.Result?.FullName);

        var uow = new Mock<IUnitOfWork>();
        repository.Object.Join(uow.Object);

        await cache.Fill(query, new Student { FullName = "Transaction" });
        var joined = cache.Query<Student>(QueryOperation.FirstOrDefault, repository.Object);
        Assert.Equal(AdviseResult.Continue, await cache.Read(joined));

        var independent = cache.Query<Student>(QueryOperation.FirstOrDefault);
        Assert.Equal(AdviseResult.Handle, await cache.Read(independent));
        Assert.Equal("Original", independent.Result?.FullName);
    }
}
