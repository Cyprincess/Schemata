using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Authorization.Scim.Handlers;
using Schemata.Authorization.Scim.Services;
using Schemata.Authorization.Foundation.Features;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Scim.Features;
using Schemata.Scim.Services;

namespace Schemata.Authorization.Scim.Features;

/// <summary>Registers Application provisioning with the shared SCIM protocol.</summary>
[DependsOn(typeof(SchemataAuthorizationFeature<,,,>))]
[DependsOn<SchemataScimFeature>]
public sealed class SchemataAuthorizationScimFeature<TApp> : FeatureBase where TApp : SchemataApplication, new()
{
    public const int DefaultPriority = SchemataAuthorizationOrders.Feature + 200_000;

    public override int Priority => DefaultPriority;

    public override void ConfigureServices(
        IServiceCollection services,
        SchemataOptions schemata,
        Configurators configurators,
        IConfiguration configuration,
        IWebHostEnvironment environment
    ) {
        services.TryAddScoped<IScimApplicationPermissionAuthorizer, DefaultScimApplicationPermissionAuthorizer>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IScimResourceHandler, ScimApplicationHandler<TApp>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IApplicationDeletion<TApp>, ScimApplicationBindingCleanup<TApp>>());
    }
}

