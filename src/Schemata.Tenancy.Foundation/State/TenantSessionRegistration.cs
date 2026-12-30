using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Session;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Schemata.Tenancy.Foundation.State;

public static class TenantStateKeys
{
    public const string SessionCache = "Schemata.Tenancy.Session.DistributedCache";
}

public sealed record TenantSessionCacheBinding(Guid TenantUid, IDistributedCache Cache);

/// <summary>
///     Registers the native session capability of one tenant profile inside the tenant
///     collection with profile-isolated cookie naming.
/// </summary>
internal static class TenantSessionRegistration
{
    /// <summary>Registers one tenant-owned session capability into the tenant collection.</summary>
    public static void Register<TStore>(IServiceCollection services, Action<SessionOptions> configure, TenantStateProfile profile)
        where TStore : class, ISessionStore {
        if (typeof(TStore) == typeof(DistributedSessionStore)) {
            var expectedTenantUid = profile.TenantUid;
            services.TryAddTransient<ISessionStore>(sp => {
                var binding = sp.GetRequiredService<TenantSessionCacheBinding>();
                if (binding.TenantUid != expectedTenantUid) {
                    throw new InvalidOperationException(
                        $"Tenant distributed session for '{expectedTenantUid:N}' cannot use a session cache bound to '{binding.TenantUid:N}'.");
                }

                return new DistributedSessionStore(binding.Cache, sp.GetRequiredService<ILoggerFactory>());
            });
        } else {
            services.TryAddTransient<ISessionStore, TStore>();
        }

        services.AddSession(configure);
        services.AddSingleton<IPostConfigureOptions<SessionOptions>>(new PostConfigureOptions<SessionOptions>(
            Options.DefaultName,
            options => options.Cookie.Name = profile.CookiePrefix
                + (string.IsNullOrEmpty(options.Cookie.Name) ? SessionDefaults.CookieName : options.Cookie.Name)));

        services.AddTenantStatePipelineProvider();
    }
}
