using Grpc.AspNetCore.Server.Model;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Core.Building;
using Schemata.Resource.Foundation.Features;
using Schemata.Transport.Grpc.Features;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Transport.Grpc.Linking;

namespace Schemata.Resource.Grpc.Features;

/// <summary>
///     Registers the resource protobuf model and binds the enabled resource methods.
///     <see cref="SchemataTransportGrpcFeature" /> supplies interceptors and server reflection.
/// </summary>
[DependsOn<SchemataResourceFeature>]
[DependsOn<SchemataTransportGrpcFeature>]
public sealed class SchemataGrpcResourceFeature : FeatureBase
{
    /// <summary>
    ///     Default endpoint priority for resource gRPC endpoints.
    /// </summary>
    public const int DefaultPriority = SchemataResourceFeature.DefaultPriority + 200_000;

    public override int Priority => DefaultPriority;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        ResourceGrpcLocalization.EnsureRegistered();
        services.TryAddScoped(typeof(ResourceService<,,,>));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IGrpcLinkTargetResolver, ResourceGrpcLinkTargetResolver>());

        services.TryAddSingleton<ResourceGrpcModel>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton(typeof(IServiceMethodProvider<>), typeof(ResourceServiceMethodProvider<>)));
    }

    public override void ConfigureEndpoints(
        IApplicationBuilder   app,
        IEndpointRouteBuilder endpoints,
        IConfiguration        configuration,
        IWebHostEnvironment   environment
    ) => endpoints.MapSchemataGrpcResources(
        app.ApplicationServices.GetRequiredService<ResourceRegistry>(),
        app.ApplicationServices.GetRequiredService<IOptions<SchemataResourceOptions>>().Value.AuthenticationScheme);
}
