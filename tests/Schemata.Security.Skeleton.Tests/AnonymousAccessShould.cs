using Schemata.Abstractions.Entities;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Tests.Fixtures;
using Xunit;

namespace Schemata.Security.Skeleton.Tests;

public class AnonymousAccessShould
{
    [Fact]
    public void IsAnonymous_NoAttribute_ReturnsFalse() {
        Assert.False(AnonymousAccess.IsAnonymous<Product>(nameof(Operations.Create)));
    }

    [Fact]
    public void IsAnonymous_AttributeWithMatchingOperation_ReturnsTrue() {
        Assert.True(AnonymousAccess.IsAnonymous<PublicProduct>(nameof(Operations.Create)));
        Assert.True(AnonymousAccess.IsAnonymous<PublicProduct>(nameof(Operations.List)));
    }

    [Fact]
    public void IsAnonymous_AttributeWithNonMatchingOperation_ReturnsFalse() {
        Assert.False(AnonymousAccess.IsAnonymous<PublicProduct>(nameof(Operations.Delete)));
    }

    [Fact]
    public void IsAnonymous_AttributeWithNoOperations_AllOperationsAnonymous() {
        Assert.True(AnonymousAccess.IsAnonymous<FullyPublicProduct>(nameof(Operations.Create)));
        Assert.True(AnonymousAccess.IsAnonymous<FullyPublicProduct>(nameof(Operations.Delete)));
        Assert.True(AnonymousAccess.IsAnonymous<FullyPublicProduct>(nameof(Operations.Get)));
    }

    [Fact]
    public void IsAnonymous_StringConstructor_MatchingEvent_ReturnsTrue() {
        Assert.True(AnonymousAccess.IsAnonymous<EventWorkflow>("Approve"));
        Assert.True(AnonymousAccess.IsAnonymous<EventWorkflow>("Reject"));
    }

    [Fact]
    public void IsAnonymous_StringConstructor_NonMatchingEvent_ReturnsFalse() {
        Assert.False(AnonymousAccess.IsAnonymous<EventWorkflow>("Cancel"));
    }

    [Fact]
    public void IsAnonymous_StringConstructor_CaseInsensitive_ReturnsTrue() {
        Assert.True(AnonymousAccess.IsAnonymous<EventWorkflow>("approve"));
    }
}
