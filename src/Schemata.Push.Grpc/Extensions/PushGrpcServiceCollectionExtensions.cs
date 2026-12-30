using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Push.Grpc;
using Grpc.AspNetCore.Server.Model;
using Schemata.Transport.Grpc.Linking;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Extension methods registering the Push gRPC control plane.</summary>
public static class PushGrpcServiceCollectionExtensions
{
    /// <summary>
    ///     Registers the Push control-plane gRPC service, model, and method provider.
    ///     Configure dispatcher security separately on the Push builder.
    /// </summary>
    public static IServiceCollection AddSchemataPushGrpc(this IServiceCollection services) {
        services.TryAddScoped<PushControlGrpcService>();
        services.TryAddSingleton<PushGrpcModel>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IGrpcLinkTargetResolver, PushLinkTargetResolver>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IServiceMethodProvider<PushControlGrpcService>, PushControlMethodProvider>());

        return services;
    }
}
