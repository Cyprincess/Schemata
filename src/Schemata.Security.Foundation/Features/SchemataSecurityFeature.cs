using System;
using System.Net.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Scheduling.Skeleton;
using Schemata.Security.Foundation.Extensions;
using Schemata.Security.Foundation.Services;
using Schemata.Security.Foundation.Stores;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Security.Foundation.Features;

/// <summary>
///     Registers default security providers for Schemata applications against a host-supplied
///     security entity type and token entity type: options validation, permission and entitlement
///     providers, the password hashers (plain default plus keyed AnyKey forwarding for
///     algorithm-keyed resolution), the secret verifier, the security store, the unified
///     token stores, and the named HTTP client for URI material fetches.
/// </summary>
/// <typeparam name="TSecurity">Concrete security entity type, must derive from <see cref="SchemataSecurity" />.</typeparam>
/// <typeparam name="TToken">Concrete token entity type, must derive from <see cref="SchemataToken" />.</typeparam>
public class SchemataSecurityFeature<TSecurity, TToken> : FeatureBase, ISecurityEntityProvider
    where TSecurity : SchemataSecurity, new()
    where TToken : SchemataToken, new()
{
    /// <summary>Default priority for security feature startup.</summary>
    public const int DefaultPriority = Orders.Extension;

    public override int Priority => DefaultPriority;

    public Type SecurityEntityType => typeof(TSecurity);

    public Type TokenEntityType => typeof(TToken);

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        services.Configure(configurators.PopOrDefault<SchemataSecurityOptions>());

        services.TryAddScoped<IPermissionResolver, DefaultPermissionResolver>();
        services.TryAddScoped<IPermissionMatcher, DefaultPermissionMatcher>();
        services.TryAddScoped(typeof(IAccessProvider<,>), typeof(DefaultAccessProvider<,>));
        services.TryAddScoped(typeof(IEntitlementProvider<,>), typeof(DefaultEntitlementProvider<,>));

        services.TryAddScoped<IPasswordHasher<SchemataSecurity>, PasswordHasher<SchemataSecurity>>();
        // The verifier resolves hashers by algorithm key; AnyKey forwards to the plain default so
        // every key resolves, and hosts override individual algorithms (bcrypt, argon2id, …).
        services.AddKeyedScoped<IPasswordHasher<SchemataSecurity>>(
            KeyedService.AnyKey, (sp, _) => sp.GetRequiredService<IPasswordHasher<SchemataSecurity>>());
        services.TryAddScoped<ISecretVerifier, SecretVerifier>();
        services.TryAddScoped<ISecurityStore<TSecurity>, SecurityStore<TSecurity>>();
        services.TryAddSingleton<ISecurityKeyCache, SecurityKeyCache>();
        services.TryAddScoped<ISecurityKeyGenerator<TSecurity>, RsaSecurityKeyGenerator<TSecurity>>();
        services.TryAddScoped<SecurityKeyRotationService<TSecurity>>();
        services.TryAddTransient<SecurityKeyRotationJob<TSecurity>>();
        services.AddOptions<SchemataSchedulingOptions>().PostConfigure<IOptions<SchemataSecurityOptions>>((scheduling, configured) => {
            var security = configured.Value;
            if (security.RotationInterval is not { } interval || security.Rotations.Count == 0) {
                return;
            }

            var type = typeof(SecurityKeyRotationJob<TSecurity>);
            if (scheduling.Jobs.Exists(job => job.JobType == type && job.Schedule is not null)) return;

            var schedule = new PeriodicSchedule(interval);
            if (scheduling.Jobs.Find(job => job.JobType == type) is { } known) {
                known.Schedule = schedule;
            } else {
                scheduling.Jobs.Add(new(type, schedule));
            }
        });

        services.AddTokenStores<TToken>();
        services.AddHttpClient(SecurityKeyMaterialExtensions.HttpClientName)
                .ConfigureHttpClient(client => client.Timeout = TimeSpan.FromSeconds(10))
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
    }
}

/// <summary>Registers default security providers against the default <see cref="SchemataSecurity" /> and <see cref="SchemataToken" /> entities.</summary>
public sealed class SchemataSecurityFeature : SchemataSecurityFeature<SchemataSecurity, SchemataToken>
{
}
