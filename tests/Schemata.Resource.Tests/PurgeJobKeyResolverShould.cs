using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;
using Schemata.Resource.Foundation;
using Schemata.Scheduling.Skeleton;
using Schemata.Resource.Tests.Fixtures;
using Xunit;

namespace Schemata.Resource.Tests;

public class PurgeJobKeyResolverShould
{
    [Fact]
    public void ResolveType_MapsPurgeKeyToClosedGenericJob() {
        Assert.Equal(typeof(PurgeJob<TrashStudent>), Resolver().ResolveType("purge:trashStudents"));
    }

    [Fact]
    public void ResolveType_ReturnsNull_ForNonSoftDeleteCollection() {
        // Student is a registered resource but is not ISoftDelete, so purge does not apply.
        Assert.Null(Resolver().ResolveType("purge:students"));
    }

    [Fact]
    public void ResolveType_ReturnsNull_ForUnknownCollection() {
        Assert.Null(Resolver().ResolveType("purge:unknown"));
    }

    [Fact]
    public void ResolveType_ReturnsNull_ForForeignKey() {
        Assert.Null(Resolver().ResolveType("jobs:something"));
    }

    [Fact]
    public void ResolveKey_MapsClosedGenericJobToPurgeKey() {
        Assert.Equal("purge:trashStudents", Resolver().ResolveKey(typeof(PurgeJob<TrashStudent>)));
    }

    [Fact]
    public void ResolveKey_ReturnsNull_ForNonPurgeJobType() {
        Assert.Null(Resolver().ResolveKey(typeof(string)));
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public void AddSchemataResources_Standalone_ResolvesJobKeyResolver_And_TypeResolver() {
        var registry = new ResourceRegistry();
        registry.Add(new(typeof(TrashStudent)), []);

        var services = new ServiceCollection();
        services.AddSingleton(registry);
        services.AddSchemataResources();

        using var provider = services.BuildServiceProvider();
        var typeResolver = provider.GetRequiredService<IResourceTypeResolver>();
        var jobKeyResolvers = provider.GetServices<IScheduledJobKeyResolver>();

        Assert.IsType<DefaultResourceTypeResolver>(typeResolver);
        var purgeResolver = Assert.Single(jobKeyResolvers, r => r is PurgeJobKeyResolver);
        Assert.Equal(typeof(PurgeJob<TrashStudent>), purgeResolver.ResolveType("purge:trashStudents"));
    }

    private static PurgeJobKeyResolver Resolver() {
        var registry = new ResourceRegistry();
        registry.Add(new(typeof(TrashStudent)), []);
        registry.Add(new(typeof(Student)), []);
        return new(new DefaultResourceTypeResolver(registry));
    }
}
