using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Schemata.Tenancy.Foundation.State;

/// <summary>
///     The native authentication graph one tenant collection needs before any scheme can be
///     declared through a state capability: a keyed native <see cref="AuthenticationService" />
///     with tenant-owned scheme provider and handler provider, and a host-delegating
///     default scheme authority.
/// </summary>
internal static class TenantAuthenticationRegistration
{
    /// <summary>Key isolating the tenant scheme table from host default-scheme resolution.</summary>
    internal const string SchemeProviderKey = "Schemata.Tenancy.Authentication.Schemes";

    /// <summary>Key under which the tenant collection registers its native authentication service.</summary>
    internal const string ServiceKey = "Schemata.Tenancy.Authentication.Native";

    /// <summary>Registers the shared keyed authentication graph unless the collection has it.</summary>
    public static void RegisterCore(IServiceCollection services, IServiceProvider host) {
        services.AddOptions();
        services.TryAddScoped<IAuthenticationService, ScopedAuthenticationService>();
        services.TryAddSingleton<IClaimsTransformation, NoopClaimsTransformation>();
        services.TryAddKeyedSingleton<IAuthenticationSchemeProvider>(SchemeProviderKey, (sp, _) => {
            var tenant     = new AuthenticationSchemeProvider(sp.GetRequiredService<IOptions<AuthenticationOptions>>());
            var hostScheme = host.GetService<IAuthenticationSchemeProvider>();
            return new HostFallbackSchemeProvider(tenant, hostScheme);
        });
        if (host.GetService<IAuthenticationSchemeProvider>() is { } hostSchemeProvider) {
            services.TryAddSingleton(hostSchemeProvider);
        } else {
            services.TryAddSingleton<IAuthenticationSchemeProvider>(sp =>
                sp.GetRequiredKeyedService<IAuthenticationSchemeProvider>(SchemeProviderKey));
        }
        services.TryAddScoped<IAuthenticationHandlerProvider>(sp => new ScopedAuthenticationHandlerProvider(
            sp, sp.GetRequiredKeyedService<IAuthenticationSchemeProvider>(SchemeProviderKey)));

        services.TryAddKeyedScoped<IAuthenticationService>(
            ServiceKey,
            (sp, _) => new AuthenticationService(
                sp.GetRequiredKeyedService<IAuthenticationSchemeProvider>(SchemeProviderKey),
                sp.GetRequiredService<IAuthenticationHandlerProvider>(),
                sp.GetRequiredService<IClaimsTransformation>(),
                sp.GetRequiredService<IOptions<AuthenticationOptions>>()));
    }

    private sealed class HostFallbackSchemeProvider(
        IAuthenticationSchemeProvider  tenant,
        IAuthenticationSchemeProvider? host
    ) : IAuthenticationSchemeProvider
    {
        public void AddScheme(AuthenticationScheme scheme) { tenant.AddScheme(scheme); }

        public async Task<IEnumerable<AuthenticationScheme>> GetAllSchemesAsync() {
            var tenantSchemes = await tenant.GetAllSchemesAsync();
            if (host is null) return tenantSchemes;
            var hostSchemes = await host.GetAllSchemesAsync();
            return tenantSchemes.Concat(hostSchemes.Where(scheme => tenantSchemes.All(item => item.Name != scheme.Name)));
        }

        public async Task<AuthenticationScheme?> GetDefaultAuthenticateSchemeAsync() {
            return await tenant.GetDefaultAuthenticateSchemeAsync()
                ?? (host is not null ? await host.GetDefaultAuthenticateSchemeAsync() : null);
        }

        public async Task<AuthenticationScheme?> GetDefaultChallengeSchemeAsync() {
            return await tenant.GetDefaultChallengeSchemeAsync()
                ?? (host is not null ? await host.GetDefaultChallengeSchemeAsync() : null);
        }

        public async Task<AuthenticationScheme?> GetDefaultForbidSchemeAsync() {
            return await tenant.GetDefaultForbidSchemeAsync()
                ?? (host is not null ? await host.GetDefaultForbidSchemeAsync() : null);
        }

        public async Task<AuthenticationScheme?> GetDefaultSignInSchemeAsync() {
            return await tenant.GetDefaultSignInSchemeAsync()
                ?? (host is not null ? await host.GetDefaultSignInSchemeAsync() : null);
        }

        public async Task<AuthenticationScheme?> GetDefaultSignOutSchemeAsync() {
            return await tenant.GetDefaultSignOutSchemeAsync()
                ?? (host is not null ? await host.GetDefaultSignOutSchemeAsync() : null);
        }

        public Task<IEnumerable<AuthenticationScheme>> GetRequestHandlerSchemesAsync() {
            return host is not null
                ? host.GetRequestHandlerSchemesAsync()
                : Task.FromResult<IEnumerable<AuthenticationScheme>>([]);
        }

        public async Task<AuthenticationScheme?> GetSchemeAsync(string name) {
            return await tenant.GetSchemeAsync(name)
                ?? (host is not null ? await host.GetSchemeAsync(name) : null);
        }

        public void RemoveScheme(string name) { tenant.RemoveScheme(name); }

        public bool TryAddScheme(AuthenticationScheme scheme) { return tenant.TryAddScheme(scheme); }
    }
}
