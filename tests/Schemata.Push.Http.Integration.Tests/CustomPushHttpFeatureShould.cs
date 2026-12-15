using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Schemata.Core;
using Schemata.Push.Foundation.Features;
using Schemata.Push.Http.Features;
using Schemata.Push.Skeleton.Entities;
using Xunit;

namespace Schemata.Push.Http.Integration.Tests;

/// <summary>
///     Proves <c>MapHttp()</c> installs the non-generic HTTP feature alongside the Push feature
///     closed on the selected subscription entity.
/// </summary>
public sealed class CustomPushHttpFeatureShould
{
    [Fact]
    public void MapHttp_Registers_Http_Feature_For_Custom_Subscription() {
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UsePush<TransportSubscription>().MapHttp();

        Assert.True(builder.HasFeature<SchemataPushHttpFeature>());
        Assert.True(builder.HasFeature<SchemataPushFeature<TransportSubscription>>());
        Assert.True(builder.HasFeature<SchemataPushFeature>());
    }

    [Fact]
    public void MapHttp_Registers_Http_Feature_For_Default_Entry() {
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UsePush().MapHttp();

        Assert.True(builder.HasFeature<SchemataPushHttpFeature>());
        Assert.True(builder.HasFeature<SchemataPushFeature<SchemataPushSubscription>>());
    }

    private sealed class TransportSubscription : SchemataPushSubscription;
}
