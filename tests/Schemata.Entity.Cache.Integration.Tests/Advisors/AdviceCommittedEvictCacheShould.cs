using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Caching.Skeleton;
using Schemata.Entity.Cache.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Tests.Shared.EntityCache;
using Xunit;

namespace Schemata.Entity.Cache.Integration.Tests.Advisors;

[Trait("Layer", "Integration")]
public class AdviceCommittedEvictCacheShould
{
    [Fact]
    public async Task Commit_WithUpdate_LatePrecommitFillCannotRepopulateCurrentGeneration() {
        using var cache = new QueryCacheTestContext();
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = cache.Query<int>(QueryOperation.Count);
        async Task FinishOldRead() {
            await cache.Read(old);
            captured.SetResult();
            await release.Task;
            await cache.Fill(old, 7);
        }
        var pending = FinishOldRead();
        try {
            await captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await cache.Commit();
            var current = cache.Query<int>(QueryOperation.Count);
            Assert.Equal(AdviseResult.Continue, await cache.Read(current));
            await cache.Fill(current, 9);
        } finally {
            release.TrySetResult();
        }
        await pending;

        var next = cache.Query<int>(QueryOperation.Count);
        Assert.Equal(AdviseResult.Handle, await cache.Read(next));
        Assert.Equal(9, next.Result);
        await cache.Commit();
        Assert.Equal(AdviseResult.Continue, await cache.Read(cache.Query<int>(QueryOperation.Count)));
    }

    [Fact]
    public async Task Commit_WithAddedEntity_InvalidatesCountAndProjection() {
        using var cache = new QueryCacheTestContext();
        var count = cache.Query<int>(QueryOperation.Count);
        var data = Array.Empty<Student>().AsQueryable().Select(s => new StudentDto(s.Uid, s.FullName));
        var projection = new QueryContext<Student, StudentDto, StudentDto>(cache.Repository, QueryOperation.FirstOrDefault, data);
        await cache.Read(count);
        await cache.Fill(count, 7);
        await cache.Read(projection);
        await cache.Fill(projection, new(Guid.NewGuid(), "Alice"));
        Assert.Equal(AdviseResult.Handle, await cache.Read(cache.Query<int>(QueryOperation.Count)));
        Assert.Equal(AdviseResult.Handle,
            await cache.Read(new QueryContext<Student, StudentDto, StudentDto>(cache.Repository, QueryOperation.FirstOrDefault, data)));

        await cache.Commit();

        Assert.Equal(AdviseResult.Continue, await cache.Read(cache.Query<int>(QueryOperation.Count)));
        Assert.Equal(AdviseResult.Continue,
            await cache.Read(new QueryContext<Student, StudentDto, StudentDto>(cache.Repository, QueryOperation.FirstOrDefault, data)));
    }

    [Fact]
    public async Task Commit_WithRemovedEntity_InvalidatesPreviouslyCachedResult() {
        using var cache = new QueryCacheTestContext();
        var query = cache.Query<Student>(QueryOperation.FirstOrDefault);
        await cache.Read(query);
        await cache.Fill(query, new() { FullName = "Alice" });
        var warm = cache.Query<Student>(QueryOperation.FirstOrDefault);
        Assert.Equal(AdviseResult.Handle, await cache.Read(warm));
        Assert.Equal("Alice", warm.Result?.FullName);

        await cache.Commit();
        Assert.Equal(AdviseResult.Continue, await cache.Read(cache.Query<Student>(QueryOperation.FirstOrDefault)));
    }

    [Fact]
    public async Task Commit_BetweenNestedQueries_PreservesEachQuerySnapshot() {
        using var cache = new QueryCacheTestContext();
        var outer = cache.Query<int>(QueryOperation.Count);
        await cache.Read(outer);
        await cache.Commit();
        var inner = cache.Query<int>(QueryOperation.Count);
        await cache.Read(inner);
        await cache.Fill(inner, 9);
        await cache.Fill(outer, 7);

        var current = cache.Query<int>(QueryOperation.Count);
        Assert.Equal(AdviseResult.Handle, await cache.Read(current));
        Assert.Equal(9, current.Result);
    }

    [Fact]
    public async Task Commit_WithConcurrentInvalidations_DoesNotReuseIntermediateGeneration() {
        using var cache = new QueryCacheTestContext();
        var old = cache.Query<int>(QueryOperation.Count);
        await cache.Read(old);
        await cache.Fill(old, 7);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = 0;
        cache.Cache.Setup(x => x.SetAsync(It.IsAny<string>(), It.IsAny<byte[]>(),
                It.IsAny<CacheEntryOptions>(), It.IsAny<CancellationToken>()))
            .Returns(async (string key, byte[] value, CacheEntryOptions options, CancellationToken _) => {
                if (Interlocked.Increment(ref writes) == 1) {
                    entered.SetResult();
                    await release.Task;
                }
                cache.Store(key, value, options);
            });
        var first = cache.Commit();
        try {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await cache.Commit();
            var intermediate = cache.Query<int>(QueryOperation.Count);
            await cache.Read(intermediate);
            await cache.Fill(intermediate, 9);
        } finally {
            release.TrySetResult();
        }
        await first;
        Assert.Equal(AdviseResult.Continue, await cache.Read(cache.Query<int>(QueryOperation.Count)));
    }

    [Fact]
    public async Task Commit_WhenEvictionSuppressed_PreservesCachedResult() {
        using var cache = new QueryCacheTestContext();
        var query = cache.Query<int>(QueryOperation.Count);
        await cache.Read(query);
        await cache.Fill(query, 7);
        await cache.Commit(new MutationOptions(IgnoreCacheEviction: true));

        var next = cache.Query<int>(QueryOperation.Count);
        Assert.Equal(AdviseResult.Handle, await cache.Read(next));
        Assert.Equal(7, next.Result);
    }

    [Fact]
    public async Task Commit_WhenEvictionSuppressed_DoesNotSuppressTheNextCommit() {
        using var cache = new QueryCacheTestContext();
        var query = cache.Query<int>(QueryOperation.Count);
        await cache.Read(query);
        await cache.Fill(query, 7);
        await cache.Commit(new MutationOptions(IgnoreCacheEviction: true));
        Assert.Equal(AdviseResult.Handle, await cache.Read(cache.Query<int>(QueryOperation.Count)));

        await cache.Commit();

        Assert.Equal(AdviseResult.Continue, await cache.Read(cache.Query<int>(QueryOperation.Count)));
    }

    [Fact]
    public async Task Commit_WithoutIgnoreCacheEviction_InvalidatesCachedResult() {
        using var cache = new QueryCacheTestContext();
        var query = cache.Query<int>(QueryOperation.Count);
        await cache.Read(query);
        await cache.Fill(query, 7);
        await cache.Commit();
        Assert.Equal(AdviseResult.Continue, await cache.Read(cache.Query<int>(QueryOperation.Count)));
    }
}
