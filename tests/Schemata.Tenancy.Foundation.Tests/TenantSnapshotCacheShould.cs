using System;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Xunit;

namespace Schemata.Tenancy.Foundation.Tests;

public sealed class TenantSnapshotCacheShould
{
    [Fact]
    public void Old_Reads_Cannot_Republish_The_Tenant_After_Burst_And_Maintenance() {
        var time = new FakeTimeProvider();
        var options = Options.Create(new SchemataTenancyOptions { SnapshotCacheExpiration = TimeSpan.FromSeconds(30) });
        var store = new TenantSnapshotStore<SchemataTenant>(options, time);
        var cache = new TenantSnapshotCache<SchemataTenant>(store);
        var staleVersion = cache.CaptureVersion();
        var victim = new SchemataTenant { Uid = new Guid(1, 0, 0, new byte[8]), DisplayName = "stale" };

        for (var i = 0; i < 6000; i++) {
            var tenant = i == 0 ? victim : new SchemataTenant { Uid = new Guid(i + 1, 0, 0, new byte[8]) };
            cache.Invalidate(tenant, [$"victim-{i}.test"]);
        }

        Assert.False(cache.TrySet(victim, staleVersion, "victim-0.test"));
        time.Advance(TimeSpan.FromMinutes(6));
        cache.Invalidate(new SchemataTenant { Uid = new Guid(6001, 0, 0, new byte[8]) }, ["fresh.test"]);
        Assert.False(cache.TrySet(victim, staleVersion, "victim-0.test"));
        Assert.False(cache.TryGetById(victim.Uid, out _));
        Assert.False(cache.TryGetByHost("victim-0.test", out _));

        var fresh = new SchemataTenant { Uid = victim.Uid, DisplayName = "fresh" };
        Assert.True(cache.TrySet(fresh, cache.CaptureVersion(), "victim-0.test"));
        Assert.True(cache.TryGetById(victim.Uid, out var byId));
        Assert.Equal(victim.Uid, byId?.Uid);
        Assert.Equal("fresh", byId?.DisplayName);
        Assert.True(cache.TryGetByHost("victim-0.test", out var byHost));
        Assert.Equal("fresh", byHost?.DisplayName);
    }
}
