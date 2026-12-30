using System;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Errors;
using Schemata.Actor.Foundation;
using Schemata.Actor.Foundation.Runtime;
using Schemata.Actor.Skeleton;
using Schemata.Actor.Skeleton.Entities;
using Schemata.Dispatch;
using Schemata.Dispatch.Runtime;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
///     Extension methods registering the in-process actor runtime.
/// </summary>
public static class ServiceCollectionExtensions
{
    private static readonly Type DefaultSystemKey = typeof(ScopedActorSystem<>);

    /// <summary>
    ///     Registers the actor runtime closed on the default persisted actor-state entity
    ///     <see cref="SchemataActor" />.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSchemataActor(this IServiceCollection services) {
        return services.AddSchemataActor<SchemataActor>();
    }

    /// <summary>
    ///     Registers <see cref="SchemataActorOptions" />, the actor registry (seeded from
    ///     registrations staged on <see cref="SchemataActorOptions.Registrations" />), the
    ///     in-process actor system factory closed on <typeparamref name="TActor" />, and the default
    ///     turn-scope factory.
    /// </summary>
    /// <typeparam name="TActor">The persisted actor-state entity type registered by the host.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSchemataActor<TActor>(this IServiceCollection services)
        where TActor : SchemataActor, new() {
        LocalizedMessageFormatter.Register(ActorResources.ResourceManager);
        services.AddOptions<SchemataActorOptions>();

        services.TryAddSingleton<IActorSystemFactory, InProcessActorSystemFactory<TActor>>();
        services.TryAddKeyedSingleton<IActorSystem>(DefaultSystemKey, static (sp, _) => {
            var system = sp.GetRequiredService<IActorSystemFactory>().Create(sp);
            return system is IActorSystemLifetime
                ? system
                : throw new InvalidOperationException("The actor system does not expose its lifetime.");
        });
        services.TryAddScoped<IActorSystem>(static sp => {
            var system = sp.GetService<IActorSystemLifetime>() switch {
                null => sp.GetRequiredKeyedService<IActorSystem>(DefaultSystemKey),
                IActorSystem actorSystem => actorSystem,
                _ => throw new InvalidOperationException("An explicit IActorSystemLifetime that does not implement IActorSystem requires a separate IActorSystem registration."),
            };
            return new ScopedActorSystem<TActor>(system, sp);
        });
        services.AddHostedService<ActorHostedService>();

        services.TryAddSingleton<IActorRegistry>(sp => {
            var registry      = new ActorRegistry();
            var registrations = sp.GetRequiredService<IOptions<SchemataActorOptions>>().Value.Registrations;
            foreach (var registration in registrations) {
                registry.Register(registration.ActorType, registration.Props);
            }

            return registry;
        });

        services.AddSchemataMessageScopeRoot();
        services.TryAddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>();
        services.TryAddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>();
        services.TryAddScoped<ActorTurnIdentity>();


        return services;
    }

    /// <summary>
    ///     Registers <typeparamref name="TFactory" /> as the factory that creates the host
    ///     <see cref="IActorSystem" />.
    /// </summary>
    /// <typeparam name="TFactory">The factory that owns the hosted actor system.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSchemataActorSystem<TFactory>(this IServiceCollection services)
        where TFactory : class, IActorSystemFactory {
        services.AddSingleton<IActorSystemFactory, TFactory>();

        return services;
    }
}
