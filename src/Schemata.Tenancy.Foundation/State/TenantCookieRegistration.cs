using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Schemata.Tenancy.Foundation.State;

/// <summary>
///     Registers one tenant-owned cookie scheme through the public
///     <c>AddAuthentication().AddCookie</c> API with profile-isolated cookie name,
///     data protection, and ticket store.
/// </summary>
internal static class TenantCookieRegistration
{
    /// <summary>Registers one tenant-owned cookie scheme into the tenant collection.</summary>
    public static void Register(
        IServiceCollection                  services,
        IServiceProvider                    host,
        string                              scheme,
        Action<CookieAuthenticationOptions> configure,
        TenantStateProfile                  profile,
        Func<Guid, ITicketStore>?           ticketStore
    ) {
        TenantAuthenticationRegistration.RegisterCore(services, host);
        services.AddAuthentication().AddCookie(scheme, configure);

        services.AddSingleton<IPostConfigureOptions<CookieAuthenticationOptions>>(sp => {
            var provider = sp.GetRequiredService<IDataProtectionProvider>();
            return new PostConfigureOptions<CookieAuthenticationOptions>(scheme, options => {
                options.Cookie.Name            = profile.CookiePrefix + Uri.EscapeDataString(scheme);
                options.DataProtectionProvider = provider;
                options.TicketDataFormat       = new TicketDataFormat(provider.CreateProtector(
                    "Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware",
                    scheme,
                    "v2"));
                options.CookieManager ??= new ChunkingCookieManager();
                if (options.SessionStore is not null) {
                    throw new InvalidOperationException("Configure the tenant ticket store through UseCookie's tenant-bound ticket store factory.");
                }
                if (ticketStore is not null) {
                    options.SessionStore = new TenantTicketHandleStore($"{profile.TenantUid:N}/", ticketStore(profile.TenantUid));
                }
            });
        });
    }
}

/// <summary>
///     Frames the cookie handle for a store already bound to the owning profile.
/// </summary>
internal sealed class TenantTicketHandleStore(string prefix, ITicketStore store) : ITicketStore
{
    public async Task<string> StoreAsync(AuthenticationTicket ticket) {
        return prefix + await store.StoreAsync(ticket);
    }

    public async Task<string> StoreAsync(AuthenticationTicket ticket, CancellationToken cancellationToken) {
        return prefix + await store.StoreAsync(ticket, cancellationToken);
    }

    public async Task<string> StoreAsync(AuthenticationTicket ticket, HttpContext httpContext, CancellationToken cancellationToken) {
        return prefix + await store.StoreAsync(ticket, httpContext, cancellationToken);
    }

    public Task RenewAsync(string key, AuthenticationTicket ticket) {
        return Bind(key) is not { } bound ? Task.CompletedTask : store.RenewAsync(bound, ticket);
    }

    public Task RenewAsync(string key, AuthenticationTicket ticket, CancellationToken cancellationToken) {
        return Bind(key) is not { } bound ? Task.CompletedTask : store.RenewAsync(bound, ticket, cancellationToken);
    }

    public Task RenewAsync(string key, AuthenticationTicket ticket, HttpContext httpContext, CancellationToken cancellationToken) {
        return Bind(key) is not { } bound ? Task.CompletedTask : store.RenewAsync(bound, ticket, httpContext, cancellationToken);
    }

    public async Task<AuthenticationTicket?> RetrieveAsync(string key) {
        return Bind(key) is not { } bound ? null : await store.RetrieveAsync(bound);
    }

    public async Task<AuthenticationTicket?> RetrieveAsync(string key, CancellationToken cancellationToken) {
        return Bind(key) is not { } bound ? null : await store.RetrieveAsync(bound, cancellationToken);
    }

    public async Task<AuthenticationTicket?> RetrieveAsync(string key, HttpContext httpContext, CancellationToken cancellationToken) {
        return Bind(key) is not { } bound ? null : await store.RetrieveAsync(bound, httpContext, cancellationToken);
    }

    public Task RemoveAsync(string key) {
        return Bind(key) is not { } bound ? Task.CompletedTask : store.RemoveAsync(bound);
    }

    public Task RemoveAsync(string key, CancellationToken cancellationToken) {
        return Bind(key) is not { } bound ? Task.CompletedTask : store.RemoveAsync(bound, cancellationToken);
    }

    public Task RemoveAsync(string key, HttpContext httpContext, CancellationToken cancellationToken) {
        return Bind(key) is not { } bound ? Task.CompletedTask : store.RemoveAsync(bound, httpContext, cancellationToken);
    }

    private string? Bind(string key) {
        return key.StartsWith(prefix, StringComparison.Ordinal) ? key[prefix.Length..] : null;
    }
}
