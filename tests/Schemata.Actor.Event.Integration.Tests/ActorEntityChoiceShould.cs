using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Actor.Event.Features;
using Schemata.Actor.Foundation.Features;
using Schemata.Actor.Skeleton;
using Schemata.Actor.Skeleton.Entities;
using Schemata.Core;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Xunit;

namespace Schemata.Actor.Event.Integration.Tests;

/// <summary>
///     A bridge feature depends on the non-generic <see cref="SchemataActorFeature" /> marker, so a
///     bridge staged before <c>UseActor&lt;TActor&gt;()</c> leaves the persisted actor-state entity
///     choice to the host instead of auto-registering the default closed feature.
/// </summary>
public class ActorEntityChoiceShould
{
    [Fact]
    public async Task Bridge_Staged_Before_UseActor_Recovers_The_Host_Defined_Actor_State() {
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.AddFeature<SchemataActorEventFeature>();
        builder.UseActor<SessionActor>(actor => {
            actor.Register<SessionProbe>("recorder");
            actor.UsePersistence();
        });

        var state = new SessionActor { ActorType = "recorder", ActorKey = "entity-choice", State = [41] };
        var repository = new Mock<IRepository<SessionActor>>(MockBehavior.Strict);
        repository.Setup(value => value.FirstOrDefaultAsync<SessionActor>(
            It.IsAny<Func<IQueryable<SessionActor>, IQueryable<SessionActor>>>(),
            It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .Returns((Func<IQueryable<SessionActor>, IQueryable<SessionActor>> query, CancellationToken _, QueryOptions _) =>
                ValueTask.FromResult(query(new[] { state }.AsQueryable()).SingleOrDefault()));

        var services = new ServiceCollection().AddSingleton(repository.Object);
        builder.Invoke(services);
        await using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var caller = root.CreateAsyncScope();

        var system = caller.ServiceProvider.GetRequiredService<IActorSystem>();
        var actor = await system.GetAsync(new("recorder", "entity-choice"));
        Assert.Equal(41, await actor.AskAsync<ReadState, int>(caller.ServiceProvider, new()));
        await system.StopAsync(actor.Id);
    }

    public sealed class SessionActor : SchemataActor;

    public sealed record ReadState : IRequest<int>;

    public sealed class SessionProbe : IPersistentActor
    {
        private int _state;

        public ValueTask OnStartedAsync(IActorContext context) => ValueTask.CompletedTask;
        public ValueTask OnReceiveAsync(IActorContext context, Envelope envelope) => context.ReplyAsync(_state);
        public ValueTask OnStoppedAsync(IActorContext context) => ValueTask.CompletedTask;
        public ValueTask<bool> OnFailedAsync(IActorContext context, Exception error) => new(false);
        public ValueTask<byte[]?> SaveStateAsync(IActorContext context) => new((byte[]?)null);

        public ValueTask LoadStateAsync(IActorContext context, byte[] state, CancellationToken ct = default) {
            _state = state[0];
            return ValueTask.CompletedTask;
        }
    }
}
