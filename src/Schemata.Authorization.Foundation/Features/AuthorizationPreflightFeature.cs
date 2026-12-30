using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Controllers;
using Schemata.Core;
using Schemata.Core.Features;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Features;

internal sealed class AuthorizationPreflightFeature : FeatureBase
{
    public override int Priority => SchemataCorsFeature.DefaultPriority - 1;

    public override void ConfigureApplication(
        IApplicationBuilder   app,
        IConfiguration        configuration,
        IWebHostEnvironment   environment
    ) {
        var services = app.ApplicationServices;
        if (!services.GetRequiredService<SchemataOptions>().HasFeature<SchemataCorsFeature>()
         || !ConnectControllerConvention.HasAction(services.GetRequiredService<IServiceProviderIsService>(), nameof(ConnectController.AuthorizeGet))) {
            return;
        }

        var issuer = CanonicalIssuer.Validate(services.GetRequiredService<IOptions<SchemataAuthorizationOptions>>().Value.Issuer);
        var path = new PathString(CanonicalIssuer.Path(issuer) + Endpoints.Authorize);
        var trailingSlash = path.Add(new PathString("/"));

        // An unsupported requested method may not select an endpoint with CORS metadata.
        app.Use(next => context => {
            var request = context.Request;
            if (!HttpMethods.IsOptions(request.Method)
             || (request.Path != path && request.Path != trailingSlash)
             || !request.Headers.ContainsKey(HeaderNames.Origin)
             || !request.Headers.ContainsKey(HeaderNames.AccessControlRequestMethod)) {
                return next(context);
            }

            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
    }
}
