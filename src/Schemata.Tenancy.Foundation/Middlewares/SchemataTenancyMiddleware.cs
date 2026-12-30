using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;

namespace Schemata.Tenancy.Foundation.Middlewares;

public sealed class SchemataTenancyMiddleware<TTenant>(RequestDelegate next) where TTenant : SchemataTenant
{
    public async Task Invoke(HttpContext http, ITenantContextInitializer<TTenant> initializer, ITenantServiceScopeFactory<TTenant> scopes) {
        await initializer.InitializeAsync(TenantResolutionStage.Request, http.RequestAborted);
        var original = http.RequestServices;
        var prior = http.Features.Get<ITenantRequestBinding>();
        var binding = new TenantRequestBinding<TTenant>(initializer, scopes, original);
        await using var owned = binding;
        await binding.OpenAsync(http);
        http.Features.Set<ITenantRequestBinding>(binding);
        try {
            // The request-stage tenant scope is attached for the rest of the pipeline; host-owned
            // authentication schemes still execute through the preserved host scope because the
            // scheme-ownership router selects the scope per operation, not per ambient attach.
            await next(http);
        } finally {
            http.RequestServices = original;
            http.Features.Set(prior);
        }
    }
}

internal sealed class TenantRequestBinding<TTenant>(ITenantContextInitializer<TTenant> initializer, ITenantServiceScopeFactory<TTenant> scopes, IServiceProvider original)
    : ITenantRequestBinding, IAsyncDisposable where TTenant : SchemataTenant
{
    private AsyncServiceScope? _scope;
    public TenantIdentity Identity { get; private set; } = new(initializer.Tenant?.Uid);
    public IServiceProvider Original { get; } = original;

    internal async Task OpenAsync(HttpContext http) {
        if (Identity == TenantIdentity.Host) return;

        var scope = await scopes.CreateAsync(Identity, http.RequestAborted);
        _scope = scope;
        http.RequestServices = scope.ServiceProvider;
    }

    public async Task BindPrincipalAsync(HttpContext http) {
        await initializer.InitializeAsync(TenantResolutionStage.Principal, http.RequestAborted);
        var selected = new TenantIdentity(initializer.Tenant?.Uid);
        if (selected == Identity || selected == TenantIdentity.Host) return;
        if (Identity != TenantIdentity.Host) throw new TenantResolveException();
        Identity = selected;
        await OpenAsync(http);
    }

    public ValueTask DisposeAsync() => _scope?.DisposeAsync() ?? ValueTask.CompletedTask;
}

public sealed class SchemataTenantPrincipalMiddleware<TTenant>(RequestDelegate next) where TTenant : SchemataTenant
{
    public async Task Invoke(HttpContext http) {
        var binding = http.Features.Get<ITenantRequestBinding>()
                   ?? throw new InvalidOperationException("The tenant request binding is unavailable.");
        await binding.BindPrincipalAsync(http);
        await next(http);
    }
}
