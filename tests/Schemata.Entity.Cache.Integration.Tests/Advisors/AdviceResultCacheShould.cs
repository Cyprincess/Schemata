using System;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.Cache.Advisors;
using Schemata.Entity.Cache.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Tests.Shared.EntityCache;
using Xunit;

namespace Schemata.Entity.Cache.Integration.Tests.Advisors;

[Trait("Layer", "Integration")]
public class AdviceResultCacheShould
{
    [Fact]
    public async Task One_Advisor_Uses_The_Cache_From_Each_Invocation_Provider() {
        using var first = new QueryCacheTestContext();
        using var second = new QueryCacheTestContext();
        var firstQuery = first.Query<int>(QueryOperation.Count);
        var secondQuery = second.Query<int>(QueryOperation.Count);
        await first.Read(firstQuery);
        await second.Read(secondQuery);
        firstQuery.Result = 7;
        secondQuery.Result = 9;
        var advisor = new AdviceResultCache<Student, Student, int>(
            Microsoft.Extensions.Options.Options.Create(first.Options));

        await advisor.AdviseAsync(first.Advice, firstQuery);
        await advisor.AdviseAsync(second.Advice, secondQuery);

        var firstHit = first.Query<int>(QueryOperation.Count);
        var secondHit = second.Query<int>(QueryOperation.Count);
        Assert.Equal(AdviseResult.Handle, await first.Read(firstHit));
        Assert.Equal(AdviseResult.Handle, await second.Read(secondHit));
        Assert.Equal(7, firstHit.Result);
        Assert.Equal(9, secondHit.Result);
    }

    [Fact]
    public async Task Fill_WithoutQuerySnapshot_DoesNotPublishResult() {
        using var cache = new QueryCacheTestContext();
        await cache.Fill(cache.Query<int>(QueryOperation.Count), 7);
        Assert.Equal(AdviseResult.Continue, await cache.Read(cache.Query<int>(QueryOperation.Count)));
    }

    [Fact]
    public async Task Fill_WithNullResult_LeavesQueryUncached() {
        using var cache = new QueryCacheTestContext();
        var query = cache.Query<Student>(QueryOperation.FirstOrDefault);
        await cache.Read(query);
        await cache.Fill(query, null!);
        Assert.Equal(AdviseResult.Continue, await cache.Read(cache.Query<Student>(QueryOperation.FirstOrDefault)));
    }

    [Fact]
    public async Task Fill_UsesConfiguredAbsoluteLifetime_DespiteRepeatedReads() {
        using var cache = new QueryCacheTestContext();
        cache.Options.Ttl = TimeSpan.FromSeconds(7);
        var query = cache.Query<int>(QueryOperation.Count);
        await cache.Read(query);
        await cache.Fill(query, 7);

        cache.Elapsed = TimeSpan.FromSeconds(6);
        var hit = cache.Query<int>(QueryOperation.Count);
        Assert.Equal(AdviseResult.Handle, await cache.Read(hit));
        Assert.Equal(7, hit.Result);
        cache.Elapsed = TimeSpan.FromSeconds(7);
        Assert.Equal(AdviseResult.Continue, await cache.Read(cache.Query<int>(QueryOperation.Count)));
    }

    [Fact]
    public async Task Fill_WhenSuppressed_DoesNotReadOrReplaceCachedResult() {
        using var cache = new QueryCacheTestContext();
        var query = cache.Query<int>(QueryOperation.Count);
        await cache.Read(query);
        await cache.Fill(query, 7);

        var suppressed = cache.Query<int>(QueryOperation.Count, options: new(IgnoreCache: true));
        Assert.Equal(AdviseResult.Continue, await cache.Read(suppressed));
        await cache.Fill(suppressed, 9);

        var next = cache.Query<int>(QueryOperation.Count);
        Assert.Equal(AdviseResult.Handle, await cache.Read(next));
        Assert.Equal(7, next.Result);
    }

    [Fact]
    public async Task Fill_AfterQuerySuppressionEnds_StillRequiresSnapshot() {
        using var cache = new QueryCacheTestContext();
        var query = cache.Query<int>(QueryOperation.Count);
        await cache.Read(cache.Query<int>(QueryOperation.Count, options: new(IgnoreCache: true)));
        await cache.Fill(query, 7);
        Assert.Equal(AdviseResult.Continue, await cache.Read(cache.Query<int>(QueryOperation.Count)));
    }


}
