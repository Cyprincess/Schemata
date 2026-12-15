using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Quota.Foundation;
using Schemata.Quota.Foundation.Features;
using Schemata.Quota.Http.Controllers;
using Schemata.Transport.Http.Features;

namespace Schemata.Quota.Http.Features;

[DependsOn<SchemataQuotaAccountingFeature>]
[DependsOn<SchemataTransportHttpFeature>]
public sealed class SchemataQuotaHttpFeature : FeatureBase
{
    public const int DefaultPriority = SchemataQuotaAccountingFeature.DefaultPriority + 100_000;

    public override int Priority => DefaultPriority;

    public override void ConfigureServices(
        IServiceCollection services,
        SchemataOptions schemata,
        Configurators configurators,
        IConfiguration configuration,
        IWebHostEnvironment environment
    ) {
        services.AddSchemataQuotaHttp();
        var scheme = schemata.Get<string>(QuotaAuthorizationRegistration.AuthenticationSchemeKey);
        if (!string.IsNullOrWhiteSpace(scheme)) {
            services.Configure<MvcOptions>(mvc => mvc.Conventions.Add(new QuotaControllerConvention(scheme)));
        }
    }

    private sealed class QuotaControllerConvention(string scheme) : IControllerModelConvention
    {
        public void Apply(ControllerModel controller) {
            if (controller.ControllerType.AsType() != typeof(QuotaController)) {
                return;
            }

            var policy = new AuthorizationPolicyBuilder(scheme).RequireAuthenticatedUser().Build();
            controller.Filters.Add(new AuthorizeFilter(policy));
        }
    }
}

