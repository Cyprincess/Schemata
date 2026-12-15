using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Push.Foundation;
using Schemata.Push.Foundation.Features;
using Schemata.Push.Http.Controllers;
using Schemata.Transport.Http.Features;

namespace Schemata.Push.Http.Features;

/// <summary>
///     Exposes the Push subscription and control endpoints over HTTP.
/// </summary>
[DependsOn(typeof(SchemataPushFeature<>))]
[DependsOn<SchemataTransportHttpFeature>]
public sealed class SchemataPushHttpFeature : FeatureBase
{
    /// <summary>Default <see cref="FeatureBase.Priority" /> for the Push.Http feature.</summary>
    public const int DefaultPriority = SchemataPushFeature.DefaultPriority + 100_000;

    public override int Priority => DefaultPriority;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        services.AddSchemataPushHttp();
        var scheme = schemata.Get<string>(PushAuthorizationRegistration.AuthenticationSchemeKey);
        if (!string.IsNullOrWhiteSpace(scheme)) {
            services.Configure<MvcOptions>(mvc => mvc.Conventions.Add(new PushControllerConvention(scheme)));
        }
    }

    private sealed class PushControllerConvention(string scheme) : IControllerModelConvention
    {
        public void Apply(ControllerModel controller) {
            if (controller.ControllerType.AsType() != typeof(PushController)) {
                return;
            }

            var policy = new AuthorizationPolicyBuilder(scheme).RequireAuthenticatedUser().Build();
            controller.Filters.Add(new AuthorizeFilter(policy));
        }
    }
}

