using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Controllers;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Transport.Http.Features;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Features;

/// <summary>
///     Deferred coordinator feature installed by <c>UseAuthorization()</c>. Resolves the host's
///     registered <see cref="ISecurityEntityProvider" /> during <see cref="ConfigureServices" /> so
///     <c>UseAuthorization()</c> and <c>UseSecurity()</c> may be called in either order.
/// </summary>
[DependsOn<SchemataAuthenticationFeature>]
[DependsOn<SchemataTransportHttpFeature>]
[DependsOn<SchemataWellKnownFeature>]
[DependsOn<AuthorizationPreflightFeature>]
public sealed class SchemataAuthorizationFeature<TApp, TAuth, TScope, TSubjectMapping> : FeatureBase
    where TApp : SchemataApplication, new()
    where TAuth : SchemataAuthorization, new()
    where TScope : SchemataScope
    where TSubjectMapping : SchemataSubjectMapping, new()
{
    private FeatureBase? _closed;

    public override int Priority => SchemataAuthorizationOrders.Feature;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        var providers = schemata.GetFeatures()?.Values.OfType<ISecurityEntityProvider>().ToArray() ?? [];
        if (providers.Length == 0) {
            throw new InvalidOperationException(
                "UseAuthorization requires a registered security feature; call UseSecurity() before or after UseAuthorization().");
        }

        if (providers.Length > 1) {
            throw new InvalidOperationException(
                $"UseAuthorization requires exactly one registered security feature but found {providers.Length}; register one UseSecurity() call.");
        }

        var security = providers[0].SecurityEntityType;
        var token    = providers[0].TokenEntityType;

        var deferred = new List<Func<Type, Type, IAuthorizationFlowFeature>>();
        configurators.PopOrDefault<List<Func<Type, Type, IAuthorizationFlowFeature>>>()(deferred);
        if (deferred.Count > 0) {
            configurators.Set<List<IAuthorizationFlowFeature>>(flows => {
                foreach (var factory in deferred) {
                    flows.Add(factory(security, token));
                }
            });
        }

        var closedType = typeof(SchemataAuthorizationFeature<,,,,,>).MakeGenericType(
            typeof(TApp), typeof(TAuth), typeof(TScope), typeof(TSubjectMapping), security, token);
        if (Activator.CreateInstance(closedType) is not FeatureBase closed) {
            throw new InvalidOperationException($"Unable to instantiate {closedType.FullName}.");
        }

        _closed = closed;
        closed.ConfigureServices(services, schemata, configurators, configuration, environment);
    }

    public override void ConfigureApplication(
        IApplicationBuilder app,
        IConfiguration configuration,
        IWebHostEnvironment environment
    ) {
        _closed?.ConfigureApplication(app, configuration, environment);
    }

    public override void ConfigureEndpoints(
        IApplicationBuilder app,
        IEndpointRouteBuilder endpoints,
        IConfiguration configuration,
        IWebHostEnvironment environment
    ) {
        _closed?.ConfigureEndpoints(app, endpoints, configuration, environment);
    }
}

/// <summary>
///     Configures the Schemata Authorization server: options validation, managers,
///     authentication schemes, claim advisors, the discovery handler, the OAuth
///     model binder, and delegates to registered <see cref="IAuthorizationFlowFeature" />s.
///     Supplies server metadata and JWKS handlers to <see cref="SchemataWellKnownFeature" />.
/// </summary>
[DependsOn<SchemataAuthenticationFeature>]
[DependsOn<SchemataTransportHttpFeature>]
[DependsOn<SchemataWellKnownFeature>]
public sealed class SchemataAuthorizationFeature<TApp, TAuth, TScope, TSubjectMapping, TSecurity, TToken> : FeatureBase
    where TApp : SchemataApplication, new()
    where TAuth : SchemataAuthorization, new()
    where TScope : SchemataScope
    where TSubjectMapping : SchemataSubjectMapping, new()
    where TSecurity : SchemataSecurity, new()
    where TToken : SchemataToken, new()
{
    public override int Priority => SchemataAuthorizationOrders.Feature;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        AuthorizationLocalization.EnsureRegistered();
        var configure = configurators.PopOrDefault<SchemataAuthorizationOptions>();

        services.AddSchemataAuthorizationOptions(configure);
        services.AddSchemataAuthorizationFlows(schemata, configurators);
        services.AddSchemataApplicationPart<SchemataAuthorizationFeature<TApp, TAuth, TScope, TSubjectMapping, TSecurity, TToken>>();
        services.AddSchemataAuthorization<TApp, TAuth, TScope, TSubjectMapping, TSecurity, TToken>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAuthorizeAdvisor<TApp>, AdviceAuthorizeStepUp<TApp>>());
        services.TryAddSingleton<IGrantSubjectClassifier, DefaultGrantSubjectClassifier>();
    }

    public override void ConfigureApplication(
        IApplicationBuilder app,
        IConfiguration configuration,
        IWebHostEnvironment environment
    ) {
        var services = app.ApplicationServices;
        var server = services.GetRequiredService<IOptions<SchemataAuthorizationOptions>>().Value;
        if (server.Issuer is not { } issuerValue) {
            throw new InvalidOperationException(string.Format(AuthorizationResources.GetResourceString(AuthorizationResources.NOT_CONFIGURED), nameof(server.Issuer)));
        }

        var issuer     = CanonicalIssuer.Validate(issuerValue);
        var issuerPath = CanonicalIssuer.Path(issuer);
        var wellKnown  = services.GetRequiredService<WellKnownOptions>();

        void MapDefault(string prefix, string path, Delegate handler) {
            var routePrefix = $"{prefix}/.well-known/";
            var suffix      = path[routePrefix.Length..];
            if (!wellKnown.Contains(prefix, suffix)) {
                wellKnown.Map(prefix, suffix, handler);
            }
        }

        async Task<IResult> Discover(
            DiscoveryHandler<TScope, TSecurity> handler,
            HttpContext                         http,
            bool                                oidc,
            CancellationToken                   ct
        ) {
            var result = await handler.GetDiscoveryDocumentAsync(issuerValue, oidc, new(http.RequestServices), ct);
            return Results.Json(result.Data);
        }

        // The OIDC metadata profile requires an authorize endpoint.
        if (ConnectControllerConvention.HasAction(services.GetRequiredService<IServiceProviderIsService>(),
            nameof(ConnectController.AuthorizeGet))) {
            MapDefault(issuerPath, CanonicalIssuer.OpenIdConfiguration(issuer), (DiscoveryHandler<TScope, TSecurity> handler, HttpContext http, CancellationToken ct) =>
                Discover(handler, http, true, ct));
        }
        MapDefault(string.Empty, CanonicalIssuer.OAuthAuthorizationServer(issuer), (DiscoveryHandler<TScope, TSecurity> handler, HttpContext http, CancellationToken ct) =>
            Discover(handler, http, false, ct));
        MapDefault(issuerPath, CanonicalIssuer.Jwks(issuer), async (JwksHandler<TSecurity> handler, HttpContext http, CancellationToken ct) => {
            var (result, maxAge) = await handler.GetDocumentAsync(ct);
            http.Response.Headers.CacheControl = FormattableString.Invariant($"max-age={maxAge}, must-revalidate");
            return Results.Json(result.Data);
        });
    }
}

/// <summary>
///     Ordering constants shared by the authorization feature set and the transport and bridge
///     features layered on it.
/// </summary>
public static class SchemataAuthorizationOrders
{
    /// <summary>Base priority for authorization feature startup.</summary>
    public const int Feature = Orders.Extension + 40_000_000;
}
