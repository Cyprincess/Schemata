using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Transport.Http.Features;

namespace Schemata.Scim.Features;

/// <summary>
///     Registers the shared SCIM protocol services, controllers, and error-handling middleware.
/// </summary>
[DependsOn<SchemataTransportHttpFeature>]
public sealed class SchemataScimFeature : FeatureBase
{
    /// <summary>Default priority for the shared SCIM protocol feature.</summary>
    public const int DefaultPriority = SchemataConstants.Orders.Extension + 140_000_000;

    public override int Priority => DefaultPriority;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) => services.AddSchemataScim();



    public override void ConfigureApplication(
        IApplicationBuilder app,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) => app.UseSchemataScimErrors();
}
