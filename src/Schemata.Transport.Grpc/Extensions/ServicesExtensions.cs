using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Grpc.AspNetCore.Server;
using Grpc.Core;
using Grpc.Reflection;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Common;
using Schemata.Transport.Grpc;
using Schemata.Transport.Grpc.Interceptors;
using Schemata.Transport.Grpc.Linking;
using Schemata.Core.Linking;
using ProtoServiceDescriptor = Google.Protobuf.Reflection.ServiceDescriptor;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
///     Registers the gRPC server, interceptors, and reflection services.
/// </summary>
public static class ServicesExtensions
{
    private const string DescriptorProperty = "Descriptor";

    /// <summary>
    ///     Adds the shared gRPC transport services: code-first protobuf-net serialization, the
    ///     <see cref="ExceptionMappingInterceptor" /> and both gRPC server reflection services.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSchemataGrpcTransport(this IServiceCollection services) {
        services.AddHttpContextAccessor();

        services.AddGrpc();
        services.PostConfigure<GrpcServiceOptions>(options => {
            if (!options.Interceptors.Any(interceptor => interceptor.Type == typeof(ExceptionMappingInterceptor))) {
                options.Interceptors.Add<ExceptionMappingInterceptor>();
            }

            if (!options.Interceptors.Any(interceptor => interceptor.Type == typeof(GrpcLinkMetadataInterceptor))) {
                options.Interceptors.Add<GrpcLinkMetadataInterceptor>();
            }
        });

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<RateLimiterOptions>, GrpcRateLimitRejection>());
        services.TryAddSingleton<ExceptionMappingInterceptor>();
        services.TryAddSingleton<GrpcLinkMetadataInterceptor>();
        services.TryAddScoped<GrpcLinkProjector>();
        services.TryAddEnumerable(ServiceDescriptor.KeyedScoped<ILinkContributor, ResourceLinkContributor>(LinkTransports.Grpc));

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IGrpcServiceDescriptorContributor, MappedGrpcServiceDescriptorContributor>());
        services.TryAddSingleton(sp => new ReflectionServiceImpl(MergeDescriptors(sp)));
        services.TryAddSingleton(sp => new ReflectionV1ServiceImpl(MergeDescriptors(sp)));

        return services;
    }

    private static ProtoServiceDescriptor[] MergeDescriptors(IServiceProvider sp) {
        var epd = sp.GetRequiredService<EndpointDataSource>();
        var protoFirst = ResolveProtoFirstDescriptors(epd).ToArray();
        var contributed = sp.GetServices<IGrpcServiceDescriptorContributor>()
                            .SelectMany(c => c.GetServiceDescriptors(sp));
        return contributed.Concat(protoFirst).ToArray();
    }

    private static IEnumerable<ProtoServiceDescriptor> ResolveProtoFirstDescriptors(EndpointDataSource epd) {
        return epd.Endpoints
                  .Select(e => e.Metadata.GetMetadata<GrpcMethodMetadata>())
                  .OfType<GrpcMethodMetadata>()
                  .Select(m => m.ServiceType)
                  .Distinct()
                  .Select(GetServiceDescriptor)
                  .Where(d => d is not null)
                  .Cast<ProtoServiceDescriptor>();
    }

    private static ProtoServiceDescriptor? GetServiceDescriptor(Type serviceType) {
        for (var t = serviceType; t is not null && t != typeof(object); t = t.BaseType) {
            var attr = t.GetCustomAttribute<BindServiceMethodAttribute>();
            if (attr is not null) {
                return AppDomainTypeCache.GetStaticProperty(attr.BindType, DescriptorProperty)
                                         ?.GetValue(null) as ProtoServiceDescriptor;
            }
        }

        return null;
    }
}
