using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Core;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.Foundation.Entities;
using Schemata.Event.Skeleton;
using Xunit;

namespace Schemata.Event.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class EventRepositoryShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Layer", "Integration")]
    public async Task Static_Only_Scope_Resolves_Neither_Subscription_Source_Nor_Repository_When_Other_Scope_Is_Dynamic(bool replaceSource) {
        var received = new List<UnnamedLocalEvent>();
        var services = new ServiceCollection();
        var builder  = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseEvent()
               .UseRepositorySubscriptions()
               .UseProducer(p => p.UseInProcess())
               .UseConsumer(c => c.ConfigureScope("dynamic-queue", _ => { }).MatchDynamic("flow"));
        builder.Invoke(services);

        services.AddScoped<IRepository<SchemataEventSubscription>>(_ =>
            throw new InvalidOperationException("Subscription repository must not be resolved for static-only scope."));
        if (replaceSource) {
            services.AddScoped<IEventSubscriptionSource>(_ =>
                throw new InvalidOperationException("Subscription source must not be resolved for static-only scope."));
        }
        services.AddSingleton<IEventHandler<UnnamedLocalEvent>>(new CallbackHandler<UnnamedLocalEvent>(received.Add));

        await using var root  = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var notice = new UnnamedLocalEvent();

        await scope.ServiceProvider.GetRequiredService<IEventBus>().PublishAsync(notice);

        Assert.Same(notice, Assert.Single(received));
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Dynamic_Repository_Matching_Enforces_Scope_Kinds_Ordinal_Event_Names_And_Correlation_Filters() {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddDbContextFactory<SubscriptionOnlyDbContext>(opts => opts.UseSqlite(connection)
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataEventSubscription, EfCoreRepository<SubscriptionOnlyDbContext, SchemataEventSubscription>>();
        services.AddScoped<IUnitOfWork<SubscriptionOnlyDbContext>, EfCoreUnitOfWork<SubscriptionOnlyDbContext>>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRepositoryAddAdvisor<SchemataEventSubscription>, SubscriptionNameAdvisor>());

        var recorder = new RecordingDynamicHandler("flow");
        var builder  = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseEvent()
               .RegisterEvent<OrderEvent>("orders/placed")
               .RegisterEvent<UpperOrderEvent>("Orders/Placed")
               .UseRepositorySubscriptions()
               .UseRepositorySubscriptions() // repeatable registration
               .UseProducer(p => p.UseInProcess())
               .UseConsumer(c => c.UseInProcess().MatchDynamic("flow"));
        builder.Invoke(services);
        services.AddSingleton<IEventHandler<IEvent>>(recorder);

        await using var root = services.BuildServiceProvider();
        await using (var setup = root.CreateAsyncScope()) {
            var db = setup.ServiceProvider.GetRequiredService<SubscriptionOnlyDbContext>();
            await db.Database.EnsureCreatedAsync();

            var repo = setup.ServiceProvider.GetRequiredService<IRepository<SchemataEventSubscription>>();
            await repo.AddAsync(new() {
                SubscriptionId = "sub-empty-filter",
                Kind           = "flow",
                EventType      = "orders/placed",
                Target         = "processes/all",
                Element        = "wait-all",
            });
            await repo.AddAsync(new() {
                SubscriptionId    = "sub-pair-hit",
                Kind              = "flow",
                EventType         = "orders/placed",
                Target            = "processes/p1",
                Token             = "processes/p1/tokens/t1",
                Element           = "wait-approve",
                CorrelationFilter = new() { ["order"] = "o-1", ["region"] = "us" },
            });
            await repo.AddAsync(new() {
                SubscriptionId    = "sub-other-kind",
                Kind              = "other",
                EventType         = "orders/placed",
                Target            = "processes/other",
                Element           = "wait-other",
            });
            await repo.AddAsync(new() {
                SubscriptionId    = "sub-upper-name",
                Kind              = "flow",
                EventType         = "Orders/Placed",
                Target            = "processes/upper",
                Element           = "wait-upper",
                CorrelationFilter = new() { ["order"] = "o-2" },
            });
            await repo.CommitAsync();
        }

        // 1. Empty correlation: only unfiltered lower-case "orders/placed" with Kind="flow".
        await PublishAsync(root, new OrderEvent("o-0"), null);
        var batch1 = Assert.Single(recorder.Batches);
        var match1 = Assert.Single(batch1);
        Assert.Equal(("sub-empty-filter", "processes/all", (string?)null, "wait-all"),
            (match1.SubscriptionId, match1.Target, match1.Token, match1.Element));
        recorder.Batches.Clear();

        // 2. Partial match, wrong key casing, wrong value: only unfiltered matches.
        await PublishAsync(root, new OrderEvent("o-1"), new Dictionary<string, string> { ["order"] = "o-1" });
        Assert.Equal(["sub-empty-filter"], Assert.Single(recorder.Batches).Select(m => m.SubscriptionId));
        recorder.Batches.Clear();

        await PublishAsync(root, new OrderEvent("o-1"), new Dictionary<string, string> { ["ORDER"] = "o-1", ["region"] = "us" });
        Assert.Equal(["sub-empty-filter"], Assert.Single(recorder.Batches).Select(m => m.SubscriptionId));
        recorder.Batches.Clear();

        await PublishAsync(root, new OrderEvent("o-1"), new Dictionary<string, string> { ["order"] = "o-1", ["region"] = "US" });
        Assert.Equal(["sub-empty-filter"], Assert.Single(recorder.Batches).Select(m => m.SubscriptionId));
        recorder.Batches.Clear();

        // 3. Full match: unfiltered + pair match, projecting Target/Token/Element; "other" kind and "Orders/Placed" excluded.
        await PublishAsync(root, new OrderEvent("o-1"), new Dictionary<string, string> { ["order"] = "o-1", ["region"] = "us", ["extra"] = "ignored" });
        var batchFull = Assert.Single(recorder.Batches);
        Assert.Equal(2, batchFull.Count);
        var pair = Assert.Single(batchFull, m => m.SubscriptionId == "sub-pair-hit");
        Assert.Equal(("flow", "orders/placed", "processes/p1", "processes/p1/tokens/t1", "wait-approve"),
            (pair.Kind, pair.EventType, pair.Target, pair.Token, pair.Element));
        recorder.Batches.Clear();

        await using var scope = root.CreateAsyncScope();
        var consumer = scope.ServiceProvider.GetRequiredService<EventConsumer>();
        var group = new EventConsumptionScope("test", new HashSet<string>(StringComparer.Ordinal) { "flow" });

        Task<EventConsumption> Consume(IEvent @event, string name, string id, string order) => consumer.ConsumeAsync(
            new(@event, name, id, new Dictionary<string, string> { ["order"] = order }, null,
                static () => ReadOnlyMemory<byte>.Empty), group, scope.ServiceProvider);

        Assert.Equal(EventConsumptionStatus.Processed, (await Consume(new OrderEvent("o-1"), "orders/placed", "evt-1", "o-1")).Status);
        Assert.Equal(EventConsumptionStatus.Ignored, (await Consume(new UpperOrderEvent("o-1"), "Orders/Placed", "evt-2", "o-1")).Status);
        Assert.Equal(EventConsumptionStatus.Processed, (await Consume(new UpperOrderEvent("o-2"), "Orders/Placed", "evt-3", "o-2")).Status);
        Assert.Equal(new[] { "sub-empty-filter", "sub-upper-name" }, recorder.Batches.Select(batch => Assert.Single(batch).SubscriptionId));
    }

    private static async Task PublishAsync<TEvent>(ServiceProvider root, TEvent @event, IReadOnlyDictionary<string, string>? correlation)
        where TEvent : IEvent {
        await using var scope = root.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IEventBus>();
        if (correlation is null) {
            await bus.PublishAsync(@event);
        } else {
            await bus.PublishAsync(@event, correlation);
        }
    }

    public sealed class UnnamedLocalEvent : IEvent;
    public sealed record OrderEvent(string OrderId) : IEvent;
    public sealed record UpperOrderEvent(string OrderId) : IEvent;

    private sealed class SubscriptionOnlyDbContext(DbContextOptions<SubscriptionOnlyDbContext> options) : DbContext(options)
    {
        public DbSet<SchemataEventSubscription> SchemataEventSubscriptions { get; set; } = null!;
    }

    private sealed class SubscriptionNameAdvisor : IRepositoryAddAdvisor<SchemataEventSubscription>
    {
        private long _sequence;

        public int Order => 50_000_000;

        public Task<AdviseResult> AdviseAsync(
            AdviceContext                          ctx,
            IRepository<SchemataEventSubscription> repository,
            SchemataEventSubscription              entity,
            MutationOptions                        options,
            CancellationToken                      ct
        ) {
            entity.Name = $"sub-{Interlocked.Increment(ref _sequence)}";
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class CallbackHandler<TEvent>(Action<TEvent> onEvent) : IEventHandler<TEvent>
        where TEvent : IEvent
    {
        public Task HandleAsync(TEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            onEvent(@event);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingDynamicHandler(string kind) : IEventHandler<IEvent>, IDynamicEventHandler
    {
        public string SubscriptionKind => kind;

        public List<IReadOnlyList<EventSubscriptionMatch>> Batches { get; } = [];

        public Task HandleAsync(IEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            Batches.Add(matches);
            return Task.CompletedTask;
        }
    }

}
