using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Caching.Skeleton;
using Schemata.Entity.Cache.Advisors;
using Schemata.Entity.Cache.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Xunit;

namespace Schemata.Entity.Cache.Tests.Advisors;

[Trait("Layer", "Unit")]
public class AdviceQueryCacheShould
{
    [Fact]
    public async Task Read_AfterFill_ReturnsSerializedResult() {
        using var cache = new QueryCacheTestContext();
        var first = cache.Query<Student>(QueryOperation.FirstOrDefault);
        Assert.Equal(AdviseResult.Continue, await cache.Read(first));
        var student = new Student { Uid = Guid.NewGuid(), FullName = "Alice" };
        await cache.Fill(first, student);
        student.FullName = "Changed after fill";

        var second = cache.Query<Student>(QueryOperation.FirstOrDefault);
        Assert.Equal(AdviseResult.Handle, await cache.Read(second));
        Assert.Equal("Alice", second.Result!.FullName);
        Assert.Equal(student.Uid, second.Result.Uid);
        var captures = cache.Advice.ServiceProvider.GetRequiredService<QueryCacheContext>();
        Assert.False(captures.TryGetKey(first, out _));
        Assert.False(captures.TryGetKey(second, out _));
    }

    [Fact]
    public async Task Pass_Through_Null_Without_Retaining_The_Captured_Generation() {
        using var cache = new QueryCacheTestContext();
        using var query = cache.Query<Student?>(QueryOperation.FirstOrDefault);
        Assert.Equal(AdviseResult.Continue, await cache.Read(query));

        var captures = cache.Advice.ServiceProvider.GetRequiredService<QueryCacheContext>();
        Assert.True(captures.TryGetKey(query, out _));
        Assert.Equal(AdviseResult.Continue, await cache.Fill(query, null));
        Assert.False(captures.TryGetKey(query, out _));
        Assert.Equal(AdviseResult.Continue, await cache.Read(cache.Query<Student>(QueryOperation.FirstOrDefault)));
    }

    [Fact]
    public async Task Read_AfterGenerationMetadataLoss_DoesNotResurrectOldResult() {
        using var cache = new QueryCacheTestContext();
        string? generationKey = null;
        cache.Cache.Setup(x => x.TryAddAsync(It.IsAny<string>(), It.IsAny<byte[]>(),
                It.IsAny<CacheEntryOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, byte[] value, CacheEntryOptions options, CancellationToken _) => {
                generationKey = key;
                cache.Store(key, value, options);
                return true;
            });
        var old = cache.Query<int>(QueryOperation.Count);
        await cache.Read(old);
        await cache.Fill(old, 7);
        cache.Remove(generationKey!);

        var current = cache.Query<int>(QueryOperation.Count);
        Assert.Equal(AdviseResult.Continue, await cache.Read(current));
        await cache.Fill(current, 9);
        var next = cache.Query<int>(QueryOperation.Count);
        Assert.Equal(AdviseResult.Handle, await cache.Read(next));
        Assert.Equal(9, next.Result);
    }

    [Fact]
    public async Task Read_WhenWeakInitializationOverlapsCommit_DoesNotRestoreOldResult() {
        using var cache = new QueryCacheTestContext();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        cache.Cache.Setup(x => x.TryAddAsync(It.IsAny<string>(), It.IsAny<byte[]>(),
                It.IsAny<CacheEntryOptions>(), It.IsAny<CancellationToken>()))
            .Returns(async (string key, byte[] value, CacheEntryOptions options, CancellationToken _) => {
                if (Interlocked.Increment(ref attempts) == 1) {
                    entered.SetResult();
                    await release.Task;
                }
                cache.Store(key, value, options);
                return true;
            });

        var delayed = cache.Query<int>(QueryOperation.Count);
        var initialization = cache.Read(delayed);
        try {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var old = cache.Query<int>(QueryOperation.Count);
            await cache.Read(old);
            await cache.Fill(old, 7);
            await cache.Commit();
        } finally {
            release.TrySetResult();
        }

        Assert.Equal(AdviseResult.Continue, await initialization);
        await cache.Fill(delayed, 9);
        var next = cache.Query<int>(QueryOperation.Count);
        Assert.Equal(AdviseResult.Handle, await cache.Read(next));
        Assert.Equal(9, next.Result);
        await cache.Commit();
        Assert.Equal(AdviseResult.Continue, await cache.Read(cache.Query<int>(QueryOperation.Count)));
    }

    [Fact]
    public async Task Read_WhenProviderCannotKeyQuery_SkipsReadAndFill() {
        using var cache = new QueryCacheTestContext();
        cache.UseUnsupportedProvider();
        var query = cache.Query<int>(QueryOperation.Count);
        Assert.Equal(AdviseResult.Continue, await cache.Read(query));
        await cache.Fill(query, 7);
        Assert.Equal(AdviseResult.Continue, await cache.Read(cache.Query<int>(QueryOperation.Count)));
    }

    [Fact]
    public async Task Read_WhenRepositoryHasNoKeyProvider_SkipsReadAndFill() {
        using var cache = new QueryCacheTestContext();
        var bare = new Mock<IRepository<Student>>();
        var query = new QueryContext<Student, int, int>(bare.Object, QueryOperation.Count, Array.Empty<Student>().AsQueryable().Select(s => s.Age));
        Assert.Equal(AdviseResult.Continue, await cache.Read(query));
        await cache.Fill(query, 7);
        Assert.Equal(AdviseResult.Continue, await cache.Read(query));
    }

    [Fact]
    public async Task Read_WhenProviderKeyDiffers_DoesNotServeOtherStore() {
        using var cache = new QueryCacheTestContext();
        cache.UseProviderKey("store-a");
        var filled = cache.Query<int>(QueryOperation.Count);
        await cache.Read(filled);
        await cache.Fill(filled, 7);

        cache.UseProviderKey("store-b");
        Assert.Equal(AdviseResult.Continue, await cache.Read(cache.Query<int>(QueryOperation.Count)));

        cache.UseProviderKey("store-a");
        var hit = cache.Query<int>(QueryOperation.Count);
        Assert.Equal(AdviseResult.Handle, await cache.Read(hit));
        Assert.Equal(7, hit.Result);
    }

    [Fact]
    public async Task Read_WhenOperationDiffers_DoesNotServeFirstResultAsSingle() {
        using var cache = new QueryCacheTestContext();
        var first = cache.Query<Student>(QueryOperation.FirstOrDefault);
        await cache.Read(first);
        await cache.Fill(first, new() { FullName = "Alice" });

        Assert.Equal(AdviseResult.Continue, await cache.Read(cache.Query<Student>(QueryOperation.SingleOrDefault)));
        Assert.Equal(AdviseResult.Handle, await cache.Read(cache.Query<Student>(QueryOperation.FirstOrDefault)));
    }

    [Fact]
    public async Task Read_WhenClientProjectionDiffers_DoesNotShareEntry() {
        using var cache = new QueryCacheTestContext();
        var data = Array.Empty<Student>().AsQueryable();
        var first = new QueryContext<Student, Student, Student>(cache.Repository, QueryOperation.FirstOrDefault,
            data.Select(row => new Student { FullName = row.FullName + "first" }));
        await cache.Read(first);
        await cache.Fill(first, new() { FullName = "Alicefirst" });

        var second = new QueryContext<Student, Student, Student>(cache.Repository, QueryOperation.FirstOrDefault,
            data.Select(row => new Student { FullName = row.FullName + "second" }));
        Assert.Equal(AdviseResult.Continue, await cache.Read(second));
        Assert.Equal(AdviseResult.Handle, await cache.Read(first));
        Assert.Equal("Alicefirst", first.Result!.FullName);
    }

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
        Assert.NotSame(ctxA, ctxB);

        var query = context.Query<int>(QueryOperation.Count);
        var adviceA = new AdviceContext(scopeA.ServiceProvider);
        var adviceB = new AdviceContext(scopeB.ServiceProvider);

        var readAdvisor = scopeA.ServiceProvider.GetServices<IRepositoryQueryAdvisor<Student, Student, int>>()
            .OfType<AdviceQueryCache<Student, Student, int>>()
            .Single();
        var fillAdvisor = scopeA.ServiceProvider.GetServices<IRepositoryResultAdvisor<Student, Student, int>>()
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
}
