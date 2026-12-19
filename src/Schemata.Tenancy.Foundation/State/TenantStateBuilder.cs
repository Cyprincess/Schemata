using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Session;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Tenancy.Skeleton.Entities;

namespace Schemata.Tenancy.Foundation.State;

/// <summary>
///     Registration-only builder handed to <see cref="TenantStateExtensions.UseState{TTenant}" />
///     callbacks while a tenant service collection is composed.
/// </summary>
/// <typeparam name="TTenant">The tenant entity type.</typeparam>
public sealed class TenantStateBuilder<TTenant>
    where TTenant : SchemataTenant
{
    /// <summary>
    ///     Creates a builder over the tenant service collection for a verified tenant.
    /// </summary>
    /// <param name="services">The tenant service collection.</param>
    /// <param name="tenantUid">The verified tenant identifier every registration is bound to.</param>
    /// <param name="host">The host provider that owns the global capability a tenant branch excludes.</param>
    public TenantStateBuilder(IServiceCollection services, Guid tenantUid, IServiceProvider host) {
        Services  = services;
        TenantUid = tenantUid;
        Host      = host;
    }

    private readonly List<AuthenticationSchemeScope> _schemes = [];
    private bool _session;
    private bool _antiforgery;

    /// <summary>Gets the tenant service collection receiving per-tenant registrations.</summary>
    public IServiceCollection Services { get; }

    /// <summary>Gets the host provider that owns the global capability a tenant branch excludes.</summary>
    public IServiceProvider Host { get; }

    /// <summary>Gets the verified tenant identifier every registration is bound to.</summary>
    public Guid TenantUid { get; }

    /// <summary>
    ///     Gets or sets the cookie namespace prefix of the composed
    ///     <see cref="TenantStateProfile" />; it is required so cookies stay distinguishable
    ///     between tenants on the same origin.
    /// </summary>
    public string? CookiePrefix { get; set; }

    /// <summary>
    ///     Declares a tenant-owned cookie scheme with profile-bound cookie name and data protection.
    /// </summary>
    /// <param name="scheme">The tenant-owned authentication scheme.</param>
    /// <param name="configure">Configures the cookie; leave <see cref="CookieAuthenticationOptions.SessionStore" /> unset.</param>
    /// <param name="ticketStore">
    ///     Optional factory for a ticket store bound to the supplied tenant ID. Use a dedicated store
    ///     or a shared backend that partitions every ticket operation by tenant before using a local
    ///     key. The store is application-owned; cookie handle framing does not partition storage.
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     <see cref="CookiePrefix" /> was not set, or <paramref name="scheme" /> was
    ///     already declared by this profile.
    /// </exception>
    public void UseCookie(string scheme, Action<CookieAuthenticationOptions> configure, Func<Guid, ITicketStore>? ticketStore = null) {
        ArgumentNullException.ThrowIfNull(configure);
        ArgumentException.ThrowIfNullOrWhiteSpace(scheme);
        if (string.IsNullOrWhiteSpace(CookiePrefix)) {
            throw new InvalidOperationException(
                $"Tenant state for '{TenantUid:N}' requires an explicit cookie prefix before UseCookie; without one cookies cannot stay distinguishable between tenants.");
        }
        if (_schemes.Any(owned => string.Equals(owned.Scheme, scheme, StringComparison.Ordinal))) {
            throw new InvalidOperationException(
                $"Authentication scheme '{scheme}' is already declared by tenant state '{TenantUid:N}'; scheme ownership is declared once.");
        }

        var profile = new TenantStateProfile(TenantUid, CookiePrefix);
        _schemes.Add(new(scheme, TenantAuthenticationRegistration.ServiceKey));
        TenantCookieRegistration.Register(Services, Host, scheme, configure, profile, ticketStore);
        Services.TryAddSingleton<IAuthenticationScopeProvider>(new TenantAuthenticationScope(_schemes));
    }

    /// <summary>
    ///     Declares a tenant-owned bearer scheme with access and refresh token protectors derived
    ///     from the profile's fixed data protection provider.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     <see cref="CookiePrefix" /> was not set, or <paramref name="scheme" /> was
    ///     already declared by this profile.
    /// </exception>
    public void UseBearer(string scheme, Action<BearerTokenOptions> configure) {
        ArgumentNullException.ThrowIfNull(configure);
        ArgumentException.ThrowIfNullOrWhiteSpace(scheme);
        if (string.IsNullOrWhiteSpace(CookiePrefix)) {
            throw new InvalidOperationException(
                $"Tenant state for '{TenantUid:N}' requires an explicit cookie prefix before UseBearer; without one the profile cannot be composed.");
        }
        if (_schemes.Any(owned => string.Equals(owned.Scheme, scheme, StringComparison.Ordinal))) {
            throw new InvalidOperationException(
                $"Authentication scheme '{scheme}' is already declared by tenant state '{TenantUid:N}'; scheme ownership is declared once.");
        }

        _schemes.Add(new(scheme, TenantAuthenticationRegistration.ServiceKey));
        TenantAuthenticationRegistration.RegisterCore(Services, Host);
        Services.AddAuthentication().AddBearerToken(scheme, configure);
        Services.AddSingleton<IPostConfigureOptions<BearerTokenOptions>>(sp => {
            var provider = sp.GetRequiredService<IDataProtectionProvider>();
            return new PostConfigureOptions<BearerTokenOptions>(scheme, options => {
                options.BearerTokenProtector = new TicketDataFormat(provider.CreateProtector(
                    "Microsoft.AspNetCore.Authentication.BearerToken", scheme, "BearerToken"));
                options.RefreshTokenProtector = new TicketDataFormat(provider.CreateProtector(
                    "Microsoft.AspNetCore.Authentication.BearerToken", scheme, "RefreshToken"));
            });
        });
        Services.TryAddSingleton<IAuthenticationScopeProvider>(new TenantAuthenticationScope(_schemes));
    }

    /// <summary>
    ///     Declares the tenant-owned session capability bound to <typeparamref name="TStore" />
    ///     with a profile-prefixed session cookie.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     <see cref="CookiePrefix" /> was not set, the capability was already declared, or
    ///     <typeparamref name="TStore" /> is the native <see cref="DistributedSessionStore" />
    ///     without a configured tenant <see cref="IDistributedCache" />.
    /// </exception>
    public void UseSession<TStore>(Action<SessionOptions> configure)
        where TStore : class, ISessionStore {
        ArgumentNullException.ThrowIfNull(configure);
        if (_session) {
            throw new InvalidOperationException(
                $"Tenant state for '{TenantUid:N}' already declares a session capability; session ownership is declared once.");
        }
        var profile = CreateProfile();

        _session = true;
        TenantSessionRegistration.Register<TStore>(Services, configure, profile);
    }

    /// <summary>
    ///     Declares the tenant-owned antiforgery capability with a profile-prefixed cookie name
    ///     and profile-isolated data protection.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     <see cref="CookiePrefix" /> was not set, or the capability was already declared.
    /// </exception>
    public void UseAntiforgery(Action<AntiforgeryOptions> configure) {
        ArgumentNullException.ThrowIfNull(configure);
        if (_antiforgery) {
            throw new InvalidOperationException(
                $"Tenant state for '{TenantUid:N}' already declares an antiforgery capability; antiforgery ownership is declared once.");
        }
        var profile = CreateProfile();

        _antiforgery = true;
        Services.AddAntiforgery(configure);
        Services.AddSingleton<IPostConfigureOptions<AntiforgeryOptions>>(new PostConfigureOptions<AntiforgeryOptions>(
            Options.DefaultName,
            options => options.Cookie.Name = profile.CookiePrefix + (options.Cookie.Name ?? AntiforgeryOptions.DefaultCookiePrefix)));
        Services.TryAddEnumerable(ServiceDescriptor.Singleton<ITenantStatePipelineValidator>(new TenantAntiforgeryStateValidator(profile, Host)));
        Services.AddTenantStatePipelineProvider();
    }

    /// <summary>Creates the profile this builder composed.</summary>
    /// <exception cref="InvalidOperationException">The cookie prefix was not supplied.</exception>
    internal TenantStateProfile CreateProfile() {
        if (CookiePrefix is not { } prefix || string.IsNullOrWhiteSpace(prefix)) {
            throw new InvalidOperationException(
                $"Tenant state for '{TenantUid:N}' requires an explicit cookie prefix; without one cookies cannot stay distinguishable between tenants.");
        }
        return new(TenantUid, prefix);
    }
}
