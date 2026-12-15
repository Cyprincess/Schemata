using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Core;
using Schemata.Security.Skeleton.Entities;

namespace Schemata.Authorization.Foundation.Features;

internal sealed class StatelessJwtValidationFeature<TApp, TSecurity, TToken> : IAuthorizationFlowFeature
    where TApp : SchemataApplication
    where TSecurity : SchemataSecurity, new()
    where TToken : SchemataToken
{
    public int Order => TokenFeature.DefaultOrder;

    public void ConfigureServices(IServiceCollection services, SchemataOptions schemata, Configurators configurators) {
        services.TryAddScoped<IAccessTokenValidator<TApp, TSecurity, TToken>, StatelessJwtAccessTokenValidator<TApp, TSecurity, TToken>>();
        services.TryAddScoped<IAccessJwtClaimsProjector, StatelessAccessJwtClaimsProjector>();
    }
}
