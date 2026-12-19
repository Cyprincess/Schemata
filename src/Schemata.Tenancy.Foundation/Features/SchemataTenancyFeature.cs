using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Tenancy.Foundation.Handlers;
using Schemata.Tenancy.Foundation.Middlewares;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Foundation.State;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Tenancy.Foundation.Features;

/// <summary>
///     Configures multi-tenancy services, context accessors, and request pipeline middleware.
/// </summary>
/// <typeparam name="TManager">The tenant manager implementation type.</typeparam>
/// <typeparam name="TTenant">The tenant entity type.</typeparam>
/// <typeparam name="TTenantHost">The tenant-host entity type.</typeparam>
public sealed class SchemataTenancyFeature<TManager, TTenant, TTenantHost> : FeatureBase, IFeatureFinalizer
    where TManager : class, ITenantManager<TTenant>
    where TTenant : SchemataTenant
    where TTenantHost : SchemataTenantHost, new()
{
    /// <summary>
    ///     Default middleware ordering priority for the tenancy feature. Tenant resolution runs
    ///     after routing (so path-based resolvers can read matched route values) and CORS, but
    ///     before authentication. The request-stage tenant scope is attached to the request for
    ///     the rest of the pipeline; each authentication operation still executes through the
    ///     scope that owns its scheme.
    /// </summary>
    public const int DefaultPriority = SchemataCorsFeature.DefaultPriority + 1_000_000;

    /// <summary>Default service-registration order for the tenancy feature.</summary>
    public const int DefaultOrder    = Orders.Max;

    public override int Order => DefaultOrder;

    public override int Priority => DefaultPriority;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        services.AddOptions<SchemataTenancyOptions>();
        services.TryAdd(ServiceDescriptor.Scoped(typeof(TenantIdentity), _ => TenantIdentity.Host));
        services.TryAddKeyedTransient<IPolicyEvaluator, PolicyEvaluator>(TenantPolicyEvaluator.ServiceKey);
        services.Replace(ServiceDescriptor.Transient<IPolicyEvaluator>(sp =>
            new TenantPolicyEvaluator(sp.GetRequiredKeyedService<IPolicyEvaluator>(TenantPolicyEvaluator.ServiceKey))));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<Microsoft.AspNetCore.RateLimiting.RateLimiterOptions>, TenantRateLimitOptions>());
        services.TryAddScoped<CreateTenantHandler<TTenant, TTenantHost>>();
        services.TryAddScoped<UpdateTenantHandler<TTenant, TTenantHost>>();
        services.TryAddScoped<DeleteTenantHandler<TTenant, TTenantHost>>();
        services.TryAddScoped<SetTenantDisplayNameHandler<TTenant, TTenantHost>>();
        services.TryAddScoped<SetTenantLocalizedDisplayNamesHandler<TTenant, TTenantHost>>();
        services.TryAddScoped<SetTenantHostsHandler<TTenant, TTenantHost>>();
        services.TryAddScoped<FindTenantByIdHandler<TTenant, TTenantHost>>();
        services.TryAddScoped<FindTenantByHostHandler<TTenant, TTenantHost>>();
        services.TryAddScoped<GetTenantHostsHandler<TTenant, TTenantHost>>();

        services.TryAddScoped<ITenantManager<TTenant>, TManager>();

        services.TryAddScoped<ITenantContextInitializer<TTenant>, SchemataTenantContextAccessor<TTenant>>();
        services.TryAddScoped<ITenantContextAccessor<TTenant>, ContextView>();

        services.TryAddSingleton<ITenantServiceScopeFactory<TTenant>, SchemataTenantServiceScopeFactory<TTenant>>();

        services.TryAddSingleton<TenantSnapshotStore<TTenant>>();
        services.TryAddScoped<TenantSnapshotCache<TTenant>>();
        services.TryAddSingleton<ITenantProviderCache, MemoryCacheTenantProviderCache>();

        services.TryAddSingleton<ITenantServiceProviderFactory<TTenant>>(sp => new SchemataTenantServiceProviderFactory<TTenant>(sp, sp.GetRequiredService<ITenantProviderCache>(), sp.GetRequiredService<IOptions<SchemataTenancyOptions>>()));

        // Resolve authentication handlers through the scheme owner's scope.
        services.TryAddKeyedScoped<IAuthenticationService>(
            ScopedAuthenticationService.HostServiceKey,
            (sp, _) => new AuthenticationService(
                sp.GetRequiredService<IAuthenticationSchemeProvider>(),
                new ScopedAuthenticationHandlerProvider(sp, sp.GetRequiredService<IAuthenticationSchemeProvider>()),
                sp.GetRequiredService<IClaimsTransformation>(),
                sp.GetRequiredService<IOptions<AuthenticationOptions>>()));
        services.Replace(ServiceDescriptor.Scoped<IAuthenticationService, ScopedAuthenticationService>());
    }

    /// <inheritdoc />
    public void FinalizeServices(
        IServiceCollection services, SchemataOptions schemata, Configurators configurators,
        IConfiguration configuration, IWebHostEnvironment environment
    ) {
        if (schemata.GetFeatures() is not { } features) return;
        foreach (var (key, feature) in features) {
            if (feature is SchemataAntiforgeryFeature) {
                features[key] = new StateFeature(feature.Priority, typeof(SchemataAntiforgeryFeature),
                    static app => app.UseAntiforgery());
                services.AddTenantStatePipelineProvider();
            } else if (Type.GetTypeFromHandle(key) is { IsGenericType: true } type
                    && type.GetGenericTypeDefinition() == typeof(SchemataSessionFeature<>)) {
                features[key] = new StateFeature(feature.Priority, typeof(SchemataSessionFeature<>),
                    static app => app.UseSession());
                services.AddTenantStatePipelineProvider();
            }
        }

        if (features.TryGetValue(typeof(SchemataAuthenticationFeature).TypeHandle, out var auth)) {
            features[typeof(SchemataAuthenticationFeature).TypeHandle] = new AuthenticationFeature(auth.Priority);
            features.Remove(typeof(SchemataTenantPrincipalFeature<TTenant>).TypeHandle);
        }
    }

    private sealed class StateFeature(int priority, Type key, Action<IApplicationBuilder> configure) : FeatureBase
    {
        public override int Priority => priority;

        public override void ConfigureApplication(
            IApplicationBuilder app, IConfiguration configuration, IWebHostEnvironment environment
        ) => app.UseTenantStatePipeline(key, configure);
    }

    private sealed class ContextView(ITenantContextInitializer<TTenant> initializer) : ITenantContextAccessor<TTenant>
    {
        public TTenant? Tenant => initializer.Tenant;

        public Task<IServiceProvider> GetBaseServiceProviderAsync(CancellationToken ct) =>
            initializer.GetBaseServiceProviderAsync(ct);
    }

    private sealed class AuthenticationFeature(int priority) : FeatureBase
    {
        public override int Priority => priority;

        public override void ConfigureApplication(
            IApplicationBuilder app,
            IConfiguration      configuration,
            IWebHostEnvironment environment
        ) {
            app.UseAuthentication();
            app.UseMiddleware<SchemataTenantPrincipalMiddleware<TTenant>>();
            app.UseAuthorization();
        }
    }

    public override void ConfigureApplication(
        IApplicationBuilder app,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        app.UseMiddleware<SchemataTenancyMiddleware<TTenant>>();
    }
}
