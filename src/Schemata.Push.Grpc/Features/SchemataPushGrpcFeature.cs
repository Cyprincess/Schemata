using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Push.Foundation;
using Schemata.Push.Foundation.Features;
using Schemata.Transport.Grpc.Features;

namespace Schemata.Push.Grpc.Features;

/// <summary>
///     Exposes the Push subscription and control endpoints over gRPC.
/// </summary>
[DependsOn(typeof(SchemataPushFeature<>))]
[DependsOn<SchemataTransportGrpcFeature>]
public sealed class SchemataPushGrpcFeature : FeatureBase
{
    /// <summary>Default <see cref="FeatureBase.Priority" /> for the Push.Grpc feature.</summary>
    public const int DefaultPriority = SchemataPushFeature.DefaultPriority + 200_000;

    public override int Priority => DefaultPriority;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        services.AddSchemataPushGrpc();
    }

    public override void ConfigureEndpoints(
        IApplicationBuilder   app,
        IEndpointRouteBuilder endpoints,
        IConfiguration        configuration,
        IWebHostEnvironment   environment
    ) {
        var service = endpoints.MapSchemataPushGrpc();
        var scheme = app.ApplicationServices.GetService<SchemataOptions>()
                        ?.Get<string>(PushAuthorizationRegistration.AuthenticationSchemeKey);
        if (!string.IsNullOrWhiteSpace(scheme)) {
            var policy = new AuthorizationPolicyBuilder(scheme).RequireAuthenticatedUser().Build();
            service.RequireAuthorization(policy);
        }
    }
}
