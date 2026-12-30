using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Actor.Foundation.Runtime;
using Schemata.Actor.Skeleton.Entities;
using Schemata.Dispatch.Runtime;

namespace Schemata.Actor.Foundation.Integration.Tests.Fixtures;

/// <summary>Builds a fresh, self-contained <see cref="InProcessActorSystem<SchemataActor>" /> over a real DI container, so tests exercise the production turn-scope factory rather than a stub.</summary>
public static class ActorSystemFactory
{
    public static (InProcessActorSystem<SchemataActor> System, ActorRegistry Registry, IServiceProvider Root) Create(Action<IServiceCollection>? configureServices = null) {
        var services = new ServiceCollection();
        configureServices?.Invoke(services);
        services.AddSingleton<Schemata.Dispatch.IMessageExecutionScopeFactory, MessageExecutionScopeFactory>();
        services.AddSingleton<Schemata.Dispatch.IMessageExecutionScopeRunner, MessageExecutionScopeRunner>();
        services.AddScoped<ActorTurnIdentity>();
        var root = services.BuildServiceProvider();

        var registry         = new ActorRegistry();
        var turnScopeFactory = new MessageExecutionScopeFactory(root.GetRequiredService<IServiceScopeFactory>());
        var system            = new InProcessActorSystem<SchemataActor>(root, registry, turnScopeFactory, Options.Create(new SchemataActorOptions()));

        return (system, registry, root);
    }
}