using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;
using Index = Schemata.Abstractions.Entities.IndexAttribute;
using Schemata.Actor.Foundation;
using Schemata.Actor.Foundation.Handlers;
using Schemata.Actor.Foundation.Runtime;
using Schemata.Actor.Skeleton;
using Schemata.Actor.Skeleton.Entities;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Dispatch;
using Schemata.Tenancy.Foundation.Features;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Dispatch;
using Schemata.Tenancy.Actor;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Xunit;

namespace Schemata.Tenancy.Actor.Integration.Tests;

[Trait("Layer", "Integration")]
public class TenantActorShould
{
    [Fact]
    public async Task Same_Type_Key_Uses_Separate_Objects_State_And_Bound_Lifecycle_Identity() {
        // A file-backed database gives every scope its own connection; the shared in-memory
        // connection used by the other fixtures cannot serve actor turns and assertions safely.
        var databasePath = Path.Combine(Path.GetTempPath(), $"schemata-tenant-actor-{Guid.NewGuid():N}.db");
        try {
            var services = new ServiceCollection();
            services.AddDbContextFactory<Database>(options => options.UseSqlite($"Data Source={databasePath}").ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            services.AddRepository<SchemataTenant, EfCoreRepository<Database, SchemataTenant>>();
            services.AddRepository<SchemataTenantHost, EfCoreRepository<Database, SchemataTenantHost>>();
            services.AddRepository<TenantSessionActor, EfCoreRepository<Database, TenantSessionActor>>();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<TenantSessionActor>, ActorName>());
            new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
                .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
            var observations = new List<(Guid? Identity, int Count)>();
            new SchemataActorBuilder(new(), services).Register<Counter>("counter", observations)
                .Register<RequestDispatchingActor>("probe", "probe").UsePersistence();
            services.AddDispatch();
            services.AddScoped<TurnMarker>();
            services.AddScoped<IActorRouting<TurnProbe>, TurnProbeRouting>();
            services.AddSingleton<IRequestRoute<TurnProbe, TurnReceipt>>(new ActorRequestRoute<TurnProbe, TurnReceipt>("probe"));
            services.AddKeyedScoped<IRequestHandler<TurnProbe, TurnReceipt>, TurnProbeHandler>("probe");
            services.AddSchemataActor<TenantSessionActor>();
            new SchemataTenancyBuilder<SchemataTenant>(services).UseActor<SchemataTenant, TenantSessionActor>().UseActorPersistence<SchemataTenant, TenantSessionActor>().UseRepositories(builder
                => builder.Services.AddTransient<IRepository<TenantSessionActor>, EfCoreRepository<Database, TenantSessionActor>>());
            await using var root = services.BuildServiceProvider();
            var a = new SchemataTenant { Name = "a" };
            var b = new SchemataTenant { Name = "b" };
            await using (var setup = root.CreateAsyncScope()) {
                await setup.ServiceProvider.GetRequiredService<Database>().Database.EnsureCreatedAsync();
                var manager = setup.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
                await manager.CreateAsync(a, default);
                await manager.CreateAsync(b, default);
            }
            var scopes = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();
            await using var scopeA = await scopes.CreateAsync(new(a.Uid));
            await using var scopeB = await scopes.CreateAsync(new(b.Uid));
            var systemA = scopeA.ServiceProvider.GetRequiredService<IActorSystem>();
            var systemB = scopeB.ServiceProvider.GetRequiredService<IActorSystem>();
            Assert.IsType<ScopedTenantActorSystem<TenantSessionActor>>(systemA);
            Assert.IsType<ScopedTenantActorSystem<TenantSessionActor>>(systemB);
            var first = await systemA.GetAsync(new("counter", "same"));
            Assert.Equal(1, await first.AskAsync<Increment, int>(scopeA.ServiceProvider, new(), MessageContexts.Capture(scopeA.ServiceProvider)));
            Assert.Equal(2, await first.AskAsync<Increment, int>(scopeA.ServiceProvider, new(), MessageContexts.Capture(scopeA.ServiceProvider)));
            var second = await systemB.GetAsync(new("counter", "same"));
            Assert.NotSame(first, second);
            var initial = await second.AskAsync<Increment, int>(scopeB.ServiceProvider, new(), MessageContexts.Capture(scopeB.ServiceProvider));
            Assert.Equal([(a.Uid, 0), (a.Uid, 1), (b.Uid, 0)], observations);
            Assert.Equal(1, initial);
            await Assert.ThrowsAsync<InvalidOperationException>(() => first.AskAsync<Increment, int>(scopeA.ServiceProvider, new(), MessageContexts.Capture(scopeB.ServiceProvider)).AsTask());
            await Assert.ThrowsAsync<InvalidOperationException>(() => first.AskAsync<Increment, int>(scopeB.ServiceProvider, new()).AsTask());
            await Assert.ThrowsAsync<InvalidOperationException>(() => first.TellAsync(scopeB.ServiceProvider, new Increment()).AsTask());
            var probeA = await systemA.GetAsync(new("probe", "same"));
            var probeB = await systemB.GetAsync(new("probe", "same"));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Assert.IsAssignableFrom<IActorTurnTarget>(probeA).IsCurrentAsync(scopeB.ServiceProvider).AsTask());
            var timeout = TimeSpan.FromSeconds(10);
            var receiptA = await probeA.AskAsync<TurnProbe, TurnReceipt>(
                scopeA.ServiceProvider, new(true), MessageContexts.Capture(scopeA.ServiceProvider), timeout);
            var receiptB = await probeB.AskAsync<TurnProbe, TurnReceipt>(
                scopeB.ServiceProvider, new(true), MessageContexts.Capture(scopeB.ServiceProvider), timeout);
            Assert.Equal(a.Uid, receiptA.Tenant);
            Assert.Equal(b.Uid, receiptB.Tenant);
            Assert.NotSame(receiptA.Marker, receiptB.Marker);
            await systemB.StopAsync(second.Id);
            await systemA.StopAsync(first.Id);
            var restored = await systemA.GetAsync(new("counter", "same"));
            Assert.Equal(3, await restored.AskAsync<Increment, int>(scopeA.ServiceProvider, new(), MessageContexts.Capture(scopeA.ServiceProvider)));
            await systemA.StopAsync(restored.Id);

            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var messageContext = MessageContexts.Capture(scopeA.ServiceProvider);
            var draining = probeA.AskAsync<TurnProbe, TurnReceipt>(scopeA.ServiceProvider,
                new(true, () => {
                    entered.SetResult();
                    return release.Task;
                }), messageContext, timeout).AsTask();
            Task shutdown;
            try {
                await entered.Task.WaitAsync(timeout);
                shutdown = root.GetRequiredService<IActorSystemLifetime>().BeginShutdown();
                await Assert.ThrowsAsync<InvalidOperationException>(() => systemA.GetAsync(new("probe", "new")));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    probeB.AskAsync<TurnProbe, TurnReceipt>(scopeB.ServiceProvider, new(false),
                        MessageContexts.Capture(scopeB.ServiceProvider), timeout).AsTask());
                Assert.False(shutdown.IsCompleted);
            } finally {
                release.TrySetResult();
            }
            Assert.Equal(a.Uid, (await draining.WaitAsync(timeout)).Tenant);
            await shutdown.WaitAsync(timeout);
            await using (var verification = root.CreateAsyncScope()) {
                var rows = await verification.ServiceProvider.GetRequiredService<Database>().Set<TenantSessionActor>().ToListAsync();
                Assert.Equal(2, rows.Count);
                Assert.Equal(3, BitConverter.ToInt32(rows.Single(row => row.TenantUid == a.Uid).State!));
                Assert.Equal(1, BitConverter.ToInt32(rows.Single(row => row.TenantUid == b.Uid).State!));
            }
        } finally {
            SqliteConnection.ClearAllPools();
            if (File.Exists(databasePath)) File.Delete(databasePath);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UseActor_Binds_TenantActorSystem_Lifetime_Without_Constructing_InProcessActorSystem(bool actorFirst) {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();

        var defaultCalls = 0;
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var services = builder.Services;
        services.AddDbContextFactory<Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<Database, SchemataTenantHost>>();
        services.AddRepository<TenantSessionActor, EfCoreRepository<Database, TenantSessionActor>>();
        services.AddSingleton<IActorSystemFactory>(new ThrowingActorSystemFactory(() => defaultCalls++));
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);

        if (actorFirst) {
            services.AddSchemataActor<TenantSessionActor>();
        }

        new SchemataTenancyBuilder<SchemataTenant>(services).UseActor<SchemataTenant, TenantSessionActor>();

        if (!actorFirst) {
            services.AddSchemataActor<TenantSessionActor>();
        }

        using var host = builder.Build();
        await host.StartAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var invocation = scope.ServiceProvider;
        var system = invocation.GetRequiredService<IActorSystem>();
        var observations = new List<(Guid? Identity, int Count)>();
        var actor = await system.SpawnAsync(new("probe", "shutdown"), new(typeof(Counter), [observations]));
        Assert.Equal(1, await actor.AskAsync<Increment, int>(
            invocation, new(), MessageContexts.Capture(invocation), timeout: TimeSpan.FromSeconds(5)));
        Assert.Equal(new (Guid?, int)[] { (null, 0) }, observations);

        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        await Assert.ThrowsAsync<InvalidOperationException>(() => system.GetAsync(actor.Id));
        await host.StopAsync();
        Assert.Equal(0, defaultCalls);
    }

    private sealed class ThrowingActorSystemFactory(Action onCreate) : IActorSystemFactory
    {
        public IActorSystem Create(IServiceProvider services) {
            onCreate();
            throw new InvalidOperationException("Default InProcessActorSystem must not be constructed.");
        }
    }

    private sealed record TurnProbe(bool Compose, Func<Task>? BeforeCompose = null) : IRequest<TurnReceipt>;
    private sealed record TurnReceipt(Guid? Tenant, TurnMarker Marker);
    private sealed class TurnMarker;

    private sealed class TurnProbeRouting : IActorRouting<TurnProbe>
    {
        public ValueTask<ActorId?> ResolveAsync(TurnProbe request, IServiceProvider services, CancellationToken ct) =>
            ValueTask.FromResult<ActorId?>(new("probe", "same"));
    }

    private sealed class TurnProbeHandler(TurnMarker marker) : IRequestHandler<TurnProbe, TurnReceipt>
    {
        public async Task<TurnReceipt> HandleAsync(TurnProbe request, AdviceContext context, CancellationToken ct = default) {
            var services = context.ServiceProvider;
            var receipt = new TurnReceipt(services.GetRequiredService<TenantIdentity>().Uid, marker);
            if (request.Compose) {
                if (request.BeforeCompose is { } beforeCompose) await beforeCompose();
                var inner = await services.GetRequiredService<IRequestExecutor>()
                    .ExecuteAsync<TurnProbe, TurnReceipt>(new(false), context, ct);
                Assert.Equal(receipt, inner);
            }
            return receipt;
        }
    }

    public sealed record Increment : IRequest<int>;

    /// <summary>The host-defined persisted actor-state entity every per-tenant runtime is closed on.</summary>
    [Index(nameof(ActorType), nameof(ActorKey), IsUnique = true, Filter = "TenantUid IS NULL")]
    [Index(nameof(TenantUid), nameof(ActorType), nameof(ActorKey), IsUnique = true, Filter = "TenantUid IS NOT NULL")]
    public sealed class TenantSessionActor : SchemataActor, ITenant
    {
        [JsonIgnore]
        public Guid? TenantUid { get; set; }
    }

    public sealed class Counter(List<(Guid? Identity, int Count)> observations) : IPersistentActor
    {
        private int _count;
        private TenantIdentity _identity;
        public async ValueTask OnStartedAsync(IActorContext context) {
            _identity = context.Services.GetRequiredService<TenantIdentity>();
            await RejectSelfStopAsync(context);
        }

        public async ValueTask OnStoppedAsync(IActorContext context) {
            Assert.Equal(_identity, context.Services.GetRequiredService<TenantIdentity>());
            await RejectSelfStopAsync(context);
        }

        public ValueTask<bool> OnFailedAsync(IActorContext context, Exception error) => ValueTask.FromResult(false);

        public async ValueTask OnReceiveAsync(IActorContext context, Envelope envelope) {
            Assert.Equal(_identity, context.Services.GetRequiredService<TenantIdentity>());
            await RejectSelfStopAsync(context);
            observations.Add((_identity.Uid, _count));
            await context.ReplyAsync(++_count);
        }

        private static Task RejectSelfStopAsync(IActorContext context) =>
            Assert.ThrowsAsync<InvalidOperationException>(() => context.Services.GetRequiredService<IActorSystem>()
                .StopAsync(context.Self).WaitAsync(TimeSpan.FromSeconds(3)));
        public ValueTask LoadStateAsync(IActorContext context, byte[] state, CancellationToken ct) { _count = BitConverter.ToInt32(state); return ValueTask.CompletedTask; }
        public ValueTask<byte[]?> SaveStateAsync(IActorContext context) => ValueTask.FromResult<byte[]?>(BitConverter.GetBytes(_count));
    }
    public sealed class Database(DbContextOptions<Database> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) {
            model.Entity<SchemataTenant>().Ignore(row => row.Hosts);
            model.Entity<SchemataTenantHost>();
            model.Entity<TenantSessionActor>();
            base.OnModelCreating(model);
        }
    }
    private sealed class ActorName : IRepositoryAddAdvisor<TenantSessionActor>
    {
        public int Order => AdviceAddCanonicalName.DefaultOrder - 1;
        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<TenantSessionActor> repository, TenantSessionActor entity, MutationOptions options, CancellationToken ct) {
            entity.Name ??= entity.Uid.ToString("N");
            return Task.FromResult(AdviseResult.Continue);
        }
    }
}
