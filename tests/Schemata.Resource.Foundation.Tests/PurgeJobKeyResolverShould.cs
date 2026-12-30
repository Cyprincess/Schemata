using Moq;
using Schemata.Abstractions.Resource;
using Schemata.Resource.Foundation;
using Schemata.Tests.Shared.Resources;
using Xunit;

namespace Schemata.Resource.Foundation.Tests;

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

    private static PurgeJobKeyResolver Resolver() {
        var types = new Mock<IResourceTypeResolver>();
        types.Setup(r => r.ResolveCollection("trashStudents")).Returns(typeof(TrashStudent));
        types.Setup(r => r.ResolveCollection("students")).Returns(typeof(Student));
        return new(types.Object);
    }
}
