using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Schemata.Actor.Foundation.Runtime;
using Schemata.Actor.Skeleton;
using Schemata.Actor.Skeleton.Entities;
using Schemata.Dispatch;
using Xunit;

namespace Schemata.Actor.Foundation.Integration.Tests;

public sealed class ActorSystemLifetimeShould
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Host_Uses_Custom_Singleton_For_Turns_And_Retirement(bool registerBeforeActor) {
        var probe = new Probe();
        using (var host = BuildHost(probe, services => {
            if (registerBeforeActor) services.AddSingleton<IActorSystem, ObservedSystem>();
            services.AddSchemataActor();
            if (!registerBeforeActor) services.AddSingleton<IActorSystem, ObservedSystem>();
            services.AddSchemataActorSystem<UnexpectedFactory>();
        })) {
            await ExerciseAsync(host, probe);
            Assert.Equal(0, probe.Disposals);
        }

        Assert.Equal(0, probe.FactoryCalls);
        Assert.Equal(1, probe.Disposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Host_And_Scoped_Calls_Share_The_Default_Factory_Path(bool replaceFactory) {
        var probe = new Probe();
        using (var host = BuildHost(probe, services => {
            services.AddSchemataActor();
            if (replaceFactory) services.AddSchemataActorSystem<ObservedFactory>();
        })) {
            await ExerciseAsync(host, probe);
        }

        if (replaceFactory) {
            Assert.Equal(1, probe.FactoryCalls);
            Assert.Equal(1, probe.Disposals);
        }
    }

    [Fact]
    public async Task Explicit_Lifetime_That_Also_Provides_Actor_Calls_Backs_The_Default_Facade() {
        var probe = new Probe();
        using (var host = BuildHost(probe, services => {
            services.AddSchemataActor();
            services.AddSingleton<IActorSystemLifetime, ObservedSystem>();
            services.AddSchemataActorSystem<UnexpectedFactory>();
        })) {
            await ExerciseAsync(host, probe);
        }

        Assert.Equal(0, probe.FactoryCalls);
        Assert.Equal(1, probe.Disposals);
    }

    [Fact]
    public async Task Default_Facade_Rejects_Lifetime_Without_Actor_Calls_Without_Creating_A_Runtime() {
        var probe = new Probe();
        using var host = BuildHost(probe, services => {
            services.AddSchemataActor();
            services.AddSingleton<IActorSystemLifetime>(new ExplicitLifetime());
            services.AddSchemataActorSystem<ObservedFactory>();
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await host.StartAsync(timeout.Token);

        await using var caller = host.Services.CreateAsyncScope();
        Assert.Throws<InvalidOperationException>(() => caller.ServiceProvider.GetRequiredService<IActorSystem>());
        Assert.Equal(0, probe.FactoryCalls);

        await host.StopAsync(timeout.Token);
    }

    [Fact]
    public async Task Explicit_Lifetime_Wins_Over_The_Ordinary_Entry_For_Host_Callbacks() {
        var probe = new Probe();
        var lifetime = new ExplicitLifetime();
        using var host = BuildHost(probe, services => {
            services.AddSingleton<IActorSystem, ObservedSystem>();
            services.AddSchemataActor();
            services.AddSingleton<IActorSystemLifetime>(lifetime);
            services.AddSchemataActorSystem<UnexpectedFactory>();
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await host.StartAsync(timeout.Token);
        await lifetime.Collecting.Task.WaitAsync(timeout.Token);
        await using (var caller = host.Services.CreateAsyncScope()) {
            var services = caller.ServiceProvider;
            var system = services.GetRequiredService<IActorSystem>();
            var actor = await system.SpawnAsync(new("probe", "manual"), new(typeof(ProbeActor), [probe]));
            var reply = await actor.AskAsync<ReadTurn, Receipt>(services, new("manual"), ct: timeout.Token);
            Assert.Equal("manual", reply.Payload);
            await system.StopAsync(actor.Id).WaitAsync(timeout.Token);
            Assert.Equal(reply, await probe.Stopped.Reader.ReadAsync(timeout.Token));
        }

        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        await lifetime.AdmissionClosed.Task.WaitAsync(timeout.Token);
        await host.StopAsync(timeout.Token);
        Assert.True(lifetime.Stopped.Task.IsCompletedSuccessfully);
        Assert.Equal(0, probe.FactoryCalls);
    }

    private static IHost BuildHost(Probe probe, Action<IServiceCollection> configure) => new HostBuilder()
        .UseDefaultServiceProvider(options => options.ValidateScopes = true)
        .ConfigureServices(services => {
            services.AddSingleton(probe);
            services.AddSingleton<TimeProvider>(probe.Clock);
            services.AddScoped<TurnMarker>();
            services.Configure<SchemataActorOptions>(options => {
                options.IdleTimeout = TimeSpan.FromMinutes(2);
                options.IdleScanInterval = TimeSpan.FromMinutes(1);
            });
            configure(services);
        }).Build();

    private static async Task ExerciseAsync(IHost host, Probe probe) {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await host.StartAsync(timeout.Token);
        Receipt idle;
        IActorRef retained;
        await using (var caller = host.Services.CreateAsyncScope()) {
            var services = caller.ServiceProvider;
            retained = await services.GetRequiredService<IActorSystem>()
                .SpawnAsync(new("probe", "idle"), new(typeof(ProbeActor), [probe]));
            idle = await retained.AskAsync<ReadTurn, Receipt>(services, new("idle-first"), ct: timeout.Token);
            Assert.Equal("idle-first", idle.Payload);
            Assert.NotEqual(services.GetRequiredService<TurnMarker>().Id, idle.Scope);
        }

        await using var next = host.Services.CreateAsyncScope();
        var invocation = next.ServiceProvider;
        var system = invocation.GetRequiredService<IActorSystem>();
        var same = await (await system.GetAsync(retained.Id))
            .AskAsync<ReadTurn, Receipt>(invocation, new("idle-second"), ct: timeout.Token);
        Assert.Equal("idle-second", same.Payload);
        Assert.Equal(idle.Instance, same.Instance);
        Assert.NotEqual(idle.Scope, same.Scope);
        var stopped = probe.Stopped.Reader.ReadAsync(timeout.Token).AsTask();
        while (!stopped.IsCompleted) {
            timeout.Token.ThrowIfCancellationRequested();
            probe.Clock.Advance(TimeSpan.FromMinutes(3));
            await Task.WhenAny(stopped, Task.Delay(10, timeout.Token));
        }
        Assert.Equal(same, await stopped);

        var reactivated = await retained.AskAsync<ReadTurn, Receipt>(invocation, new("reactivated"), ct: timeout.Token);
        Assert.Equal("reactivated", reactivated.Payload);
        Assert.NotEqual(same.Instance, reactivated.Instance);
        await system.StopAsync(retained.Id).WaitAsync(timeout.Token);
        Assert.Equal(reactivated, await probe.Stopped.Reader.ReadAsync(timeout.Token));

        var finalActor = await system.SpawnAsync(new("probe", "host"), new(typeof(ProbeActor), [probe]));
        var final = await finalActor.AskAsync<ReadTurn, Receipt>(invocation, new("host-stop"), ct: timeout.Token);
        Assert.Equal("host-stop", final.Payload);
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        await Assert.ThrowsAsync<InvalidOperationException>(() => system.GetAsync(finalActor.Id));
        await host.StopAsync(timeout.Token);
        Assert.Equal(final, await probe.Stopped.Reader.ReadAsync(timeout.Token));
        Assert.False(probe.Stopped.Reader.TryRead(out _));
    }

    public sealed class Probe
    {
        public FakeTimeProvider Clock { get; } = new();
        public Channel<Receipt> Stopped { get; } = Channel.CreateUnbounded<Receipt>();
        public int FactoryCalls;
        public int Disposals;
    }

    public sealed record ReadTurn(string Payload) : IRequest<Receipt>;
    public sealed record Receipt(string Payload, Guid Instance, Guid Scope);

    private sealed class TurnMarker
    {
        public Guid Id { get; } = Guid.NewGuid();
    }

    public sealed class ProbeActor(Probe probe) : IActor
    {
        private readonly Guid _instance = Guid.NewGuid();
        private Receipt? _last;

        public ValueTask OnStartedAsync(IActorContext context) => ValueTask.CompletedTask;

        public async ValueTask OnReceiveAsync(IActorContext context, Envelope envelope) {
            if (envelope.Payload is ReadTurn read) {
                var receipt = new Receipt(read.Payload, _instance, context.Services.GetRequiredService<TurnMarker>().Id);
                _last = receipt;
                await context.ReplyAsync(receipt);
            }
        }

        public ValueTask<bool> OnFailedAsync(IActorContext context, Exception error) => new(false);

        public ValueTask OnStoppedAsync(IActorContext context) => _last is { } last
            ? probe.Stopped.Writer.WriteAsync(last)
            : ValueTask.CompletedTask;
    }

    private sealed class ObservedSystem(IServiceProvider provider, IActorRegistry registry,
        IMessageExecutionScopeFactory scopes, IOptions<SchemataActorOptions> options, Probe probe)
        : IActorSystem, IActorSystemLifetime
    {
        private readonly InProcessActorSystem<SchemataActor> _runtime = new(provider, registry, scopes, options, probe.Clock);

        public Task<IActorRef> SpawnAsync(ActorId id, Props props) => _runtime.SpawnAsync(id, props);
        public Task<IActorRef> GetAsync(ActorId id) => _runtime.GetAsync(id);
        public Task StopAsync(ActorId id) => _runtime.StopAsync(id);
        public Task BeginShutdown() => _runtime.BeginShutdown();
        public Task ShutdownAsync(CancellationToken cancellationToken) => _runtime.ShutdownAsync(cancellationToken);
        public Task CollectIdleAsync(CancellationToken cancellationToken) => _runtime.CollectIdleAsync(cancellationToken);

        public ValueTask DisposeAsync() {
            Interlocked.Increment(ref probe.Disposals);
            return _runtime.DisposeAsync();
        }
    }

    private sealed class ObservedFactory(Probe probe) : IActorSystemFactory
    {
        public IActorSystem Create(IServiceProvider services) {
            Interlocked.Increment(ref probe.FactoryCalls);
            return ActivatorUtilities.CreateInstance<ObservedSystem>(services);
        }
    }

    private sealed class UnexpectedFactory(Probe probe) : IActorSystemFactory
    {
        public IActorSystem Create(IServiceProvider services) {
            Interlocked.Increment(ref probe.FactoryCalls);
            throw new InvalidOperationException("The default factory was invoked despite a host override.");
        }
    }

    private sealed class ExplicitLifetime : IActorSystemLifetime
    {
        public TaskCompletionSource Collecting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AdmissionClosed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task CollectIdleAsync(CancellationToken cancellationToken) {
            Collecting.SetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        public Task BeginShutdown() {
            AdmissionClosed.SetResult();
            return Task.CompletedTask;
        }

        public Task ShutdownAsync(CancellationToken cancellationToken) {
            Stopped.SetResult();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
