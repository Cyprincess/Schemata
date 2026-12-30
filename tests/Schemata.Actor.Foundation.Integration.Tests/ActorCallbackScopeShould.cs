using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Actor.Foundation;
using Schemata.Actor.Foundation.Runtime;
using Schemata.Actor.Skeleton;
using Schemata.Actor.Skeleton.Entities;
using Schemata.Dispatch;
using Xunit;

namespace Schemata.Actor.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ActorCallbackScopeShould
{
    [Fact]
    public async Task Ordinary_Runtime_Captures_Scoped_Propagators_Without_Root_Resolution() {
        var captureProviders = new List<IServiceProvider>();
        var propagation = new Mock<IMessageContextPropagator>();
        propagation.Setup(value => value.Capture(It.IsAny<IDictionary<string, string?>>(), It.IsAny<IServiceProvider>()))
            .Callback<IDictionary<string, string?>, IServiceProvider>((_, provider) => captureProviders.Add(provider));
        var services = new ServiceCollection();
        services.AddSchemataActor();
        services.AddScoped(_ => propagation.Object);
        services.AddSingleton<Schemata.Dispatch.IMessageExecutionScopeFactory, Schemata.Dispatch.Runtime.MessageExecutionScopeFactory>();
        services.AddSingleton<Schemata.Dispatch.IMessageExecutionScopeRunner, Schemata.Dispatch.Runtime.MessageExecutionScopeRunner>();
        await using var host = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var scopes = new Schemata.Dispatch.Runtime.MessageExecutionScopeFactory(host.GetRequiredService<IServiceScopeFactory>());
        await using var system = new InProcessActorSystem<SchemataActor>(host, new ActorRegistry(), scopes, Options.Create(new SchemataActorOptions()));
        await using var caller = host.CreateAsyncScope();
        var reference = await system.SpawnAsync(new("probe", "host"), new(typeof(PlainProbeActor)));
        await reference.AskAsync<Read, Guid?>(caller.ServiceProvider, new());
        Assert.NotEmpty(captureProviders);
        Assert.DoesNotContain(host, captureProviders);
        await system.ShutdownAsync(default);
    }

    [Fact]
    public async Task Actor_Restore_Failure_Disposes_Created_Scope_And_Preserves_Cleanup_Failure() {
        var entry = new InvalidOperationException("restore");
        var cleanup = new InvalidOperationException("cleanup");
        var resource = new Mock<IAsyncDisposable>();
        resource.Setup(value => value.DisposeAsync()).Throws(cleanup);
        var injectTurnFailure = false;
        var propagator = new Mock<IMessageContextPropagator>();
        propagator.Setup(value => value.RestoreAsync(It.IsAny<IReadOnlyDictionary<string, string?>>(), It.IsAny<IServiceProvider>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyDictionary<string, string?> _, IServiceProvider target, CancellationToken _) => {
                if (!injectTurnFailure) return ValueTask.CompletedTask;
                injectTurnFailure = false;
                target.GetRequiredService<IAsyncDisposable>();
                return ValueTask.FromException(entry);
            });
        var scopes = new Mock<IMessageExecutionScopeFactory>();
        var services = new ServiceCollection();
        services.AddSchemataActor();
        services.AddScoped(_ => resource.Object);
        services.AddScoped(_ => propagator.Object);
        services.AddSingleton(scopes.Object);
        services.AddSingleton<IMessageExecutionScopeRunner, Schemata.Dispatch.Runtime.MessageExecutionScopeRunner>();
        await using var root = services.BuildServiceProvider();
        scopes.Setup(value => value.CreateAsync(It.IsAny<MessageContext?>(), It.IsAny<CancellationToken>()))
            .Returns<MessageContext?, CancellationToken>((_, _) => ValueTask.FromResult(new MessageExecutionScope(root.CreateAsyncScope())));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actor = new Mock<IActor>();
        actor.Setup(value => value.OnStartedAsync(It.IsAny<IActorContext>())).Returns(async () => {
            started.TrySetResult();
            await release.Task;
        });
        await using var system = new InProcessActorSystem<SchemataActor>(root, new ActorRegistry(), scopes.Object, Options.Create(new SchemataActorOptions()));
        var reference = await system.SpawnAsync(new("probe", "entry"), new(typeof(ActorAdapter), [actor.Object]));
        Task<Guid?> ask;
        try {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            injectTurnFailure = true;
            ask = reference.AskAsync<Read, Guid?>(root, new()).AsTask();
        } finally {
            release.TrySetResult();
        }
        var failure = await Assert.ThrowsAsync<AggregateException>(() => ask.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Contains(entry, failure.Flatten().InnerExceptions);
        Assert.Contains(cleanup, failure.Flatten().InnerExceptions);
        await system.ShutdownAsync(default);
        actor.Verify(value => value.OnReceiveAsync(It.IsAny<IActorContext>(), It.IsAny<Envelope>()), Times.Never);
        resource.Verify(value => value.DisposeAsync(), Times.Once);
    }

    public sealed class ActorAdapter(IActor inner) : IActor
    {
        public ValueTask OnStartedAsync(IActorContext context) => inner.OnStartedAsync(context);
        public ValueTask OnStoppedAsync(IActorContext context) => inner.OnStoppedAsync(context);
        public ValueTask<bool> OnFailedAsync(IActorContext context, Exception error) => inner.OnFailedAsync(context, error);
        public ValueTask OnReceiveAsync(IActorContext context, Envelope envelope) => inner.OnReceiveAsync(context, envelope);
    }

    public sealed record Read : IRequest<Guid?>;
    private sealed class PlainProbeActor : IActor
    {
        public ValueTask OnStartedAsync(IActorContext context) => ValueTask.CompletedTask;
        public ValueTask OnStoppedAsync(IActorContext context) => ValueTask.CompletedTask;
        public ValueTask<bool> OnFailedAsync(IActorContext context, Exception error) => ValueTask.FromResult(false);
        public ValueTask OnReceiveAsync(IActorContext context, Envelope envelope) => context.ReplyAsync(Guid.Empty);
    }

}
