using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Core;
using Schemata.Quota.Grpc.Features;
using Schemata.Transport.Grpc.Features;
using Schemata.Transport.Grpc.Interceptors;
using Xunit;

namespace Schemata.Quota.Grpc.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class QuotaGrpcFeatureShould
{
    [Fact]
    public void MapGrpc_Registers_Transport_Feature_While_Standalone_Extension_Leaves_Transport_To_Feature() {
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseQuotaAccounting().MapGrpc();

        Assert.True(builder.HasFeature<SchemataQuotaGrpcFeature>());
        Assert.True(builder.HasFeature<SchemataTransportGrpcFeature>());

        var standalone = new ServiceCollection();
        standalone.AddSchemataQuotaGrpc();
        using var provider = standalone.BuildServiceProvider();
        Assert.Null(provider.GetService<ExceptionMappingInterceptor>());
    }
}
