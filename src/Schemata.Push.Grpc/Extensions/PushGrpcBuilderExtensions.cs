using Schemata.Push.Foundation.Builders;
using Schemata.Push.Grpc.Features;

// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary><see cref="SchemataPushBuilder" /> extensions for the Push gRPC control plane.</summary>
public static class PushGrpcBuilderExtensions
{
    /// <summary>Registers <see cref="SchemataPushGrpcFeature" /> on the push builder.</summary>
    public static SchemataPushBuilder UseGrpc(this SchemataPushBuilder builder) {
        builder.AddFeature<SchemataPushGrpcFeature>();
        return builder;
    }
}
