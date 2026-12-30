using System.Data;
using System.Linq;
using System.Threading;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Event.Foundation.Runtime;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Foundation.Integration.Tests.Fixtures;
using Schemata.Entity.Repository.Advisors;
using Schemata.Tests;
using System;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Entity.Repository;
using Schemata.Event.Foundation.Entities;
using Schemata.Event.Skeleton;
using Schemata.Flow.Event.Handlers;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;
using SystemTask = System.Threading.Tasks.Task;

namespace Schemata.Flow.Event.Integration.Tests;

public sealed class FlowEventCatchHandlerShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async SystemTask Concurrent_Arms_Insert_Then_Repair_The_Same_Message_Subscription(bool linq) {
        IFlowIntegrationFixture fixture = linq
            ? new LinqToDbFlowFixture { ConfigureServices = Configure }
            : new EfCoreFlowFixture { ConfigureServices = Configure };
        var lifetime = (IAsyncLifetime)fixture;
        await lifetime.InitializeAsync();
        const string process = "processes/p1";
        const string token = "processes/p1/tokens/t1";
        var definition = new ProcessDefinition();
        definition.Elements.Add(new FlowEvent {
            Name = "payment", Position = EventPosition.IntermediateCatch, Definition = new Message { Name = "paid" },
        });
        try {
            await RaceAsync("insert");
            var created = await ReadAsync();
            Assert.Equal("paid", created.EventType);
            Assert.Equal(token, created.Token);
            AssertRouting(created);

            using (var scope = fixture.CreateScope()) {
                var repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataEventSubscription>>();
                var persisted = await repository.FindAsync([created.Uid]);
                Assert.NotNull(persisted);
                persisted.CorrelationFilter = new() { [FlowConstants.EventSubscriptions.TokenKey] = "other" };
                await repository.UpdateAsync(persisted);
                await repository.CommitAsync();
            }

            await RaceAsync("update");
            var repaired = await ReadAsync();
            Assert.Equal(created.Uid, repaired.Uid);
            AssertRouting(repaired);
        } finally {
            await lifetime.DisposeAsync();
        }

        static void Configure(IServiceCollection services) {
            services.AddScoped<IEventSubscriptionSource, RepositoryEventSubscriptionSource>();
            services.AddScoped<FlowEventCatchHandler>();
            services.AddScoped<SubscriptionWrite>();
            services.AddScoped<IRepositoryAddAdvisor<SchemataEventSubscription>, ObserveInsert>();
            services.AddScoped<IRepositoryUpdateAdvisor<SchemataEventSubscription>, ObserveUpdate>();
        }

        async SystemTask RaceAsync(string expected) {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var rendezvous = new TwoWriterRendezvous();
            var results = await SystemTask.WhenAll(SystemTask.Run(ArmAsync), SystemTask.Run(ArmAsync));
            Assert.Single(results, value => value == expected);
            Assert.Single(results, value => value is "unchanged" or "conflict");

            async System.Threading.Tasks.Task<string> ArmAsync() {
                using var scope = fixture.CreateScope();
                var services = scope.ServiceProvider;
                var write = services.GetRequiredService<SubscriptionWrite>();
                await rendezvous.ArriveAsync(deadline.Token);
                try {
                    var repository = services.GetRequiredService<IRepository<SchemataEventSubscription>>();
                    await using var unit = repository.Begin(IsolationLevel.Serializable);
                    var snapshot = new ProcessSnapshot { Process = new() { CanonicalName = process }, Tokens = [], Transitions = [] };
                    await services.GetRequiredService<FlowEventCatchHandler>().ArmAsync(new() {
                        Definition = definition, Snapshot = snapshot,
                        Token = new() { CanonicalName = token, ScopeName = "", StateName = "payment", Status = "Waiting", WaitingAtName = "payment" },
                        UnitOfWork = unit,
                        Execution = new FlowExecutionContext(unit, services) {
                            CreateProcessAsync = (_, _) => throw new InvalidOperationException("Unexpected process creation."),
                            CreateTokenAsync = (_, _) => throw new InvalidOperationException("Unexpected token creation."),
                            PersistSnapshotAsync = (_, _) => throw new InvalidOperationException("Unexpected snapshot persistence."),
                        },
                    }, deadline.Token);
                    await unit.CommitAsync(deadline.Token);
                    return write.Operation ?? "unchanged";
                } catch (AbortedException) {
                    return "conflict";
                }
            }
        }

        async System.Threading.Tasks.Task<SchemataEventSubscription> ReadAsync() {
            using var scope = fixture.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataEventSubscription>>();
            return Assert.Single(await repository.ListAsync(q => q.Where(row => row.Target == process)).ToListAsync());
        }

        static void AssertRouting(SchemataEventSubscription subscription) {
            Assert.NotNull(subscription.CorrelationFilter);
            Assert.Equal(2, subscription.CorrelationFilter.Count);
            Assert.Equal(process, subscription.CorrelationFilter[FlowConstants.EventSubscriptions.ProcessKey]);
            Assert.Equal(token, subscription.CorrelationFilter[FlowConstants.EventSubscriptions.TokenKey]);
        }
    }

    private sealed class SubscriptionWrite
    {
        public string? Operation { get; set; }
    }

    private sealed class ObserveInsert(SubscriptionWrite write) : IRepositoryAddAdvisor<SchemataEventSubscription>
    {
        public int Order => 0;
        public System.Threading.Tasks.Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataEventSubscription> repository,
            SchemataEventSubscription entity, MutationOptions options, CancellationToken ct) {
            write.Operation = "insert";
            return System.Threading.Tasks.Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class ObserveUpdate(SubscriptionWrite write) : IRepositoryUpdateAdvisor<SchemataEventSubscription>
    {
        public int Order => 0;
        public System.Threading.Tasks.Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataEventSubscription> repository,
            SchemataEventSubscription entity, MutationOptions options, CancellationToken ct) {
            write.Operation = "update";
            return System.Threading.Tasks.Task.FromResult(AdviseResult.Continue);
        }
    }

    [Theory]
    [InlineData(typeof(IEventSubscriptionSource))]
    [InlineData(typeof(IRepository<SchemataEventSubscription>))]
    [InlineData(typeof(IResourceMutation<SchemataEventSubscription>))]
    public async SystemTask Missing_Subscription_Backend_Rejects_An_Event_Wait_But_Not_Ordinary_Work(Type missing) {
        var services = new ServiceCollection().AddScoped<FlowEventCatchHandler>();
        if (missing != typeof(IEventSubscriptionSource)) {
            services.AddSingleton(Mock.Of<IEventSubscriptionSource>(MockBehavior.Strict));
        }
        if (missing != typeof(IRepository<SchemataEventSubscription>)) {
            services.AddSingleton(Mock.Of<IRepository<SchemataEventSubscription>>(MockBehavior.Strict));
        }
        if (missing != typeof(IResourceMutation<SchemataEventSubscription>)) {
            services.AddSingleton(Mock.Of<IResourceMutation<SchemataEventSubscription>>(MockBehavior.Strict));
        }
        using var root = services.BuildServiceProvider(validateScopes: true);
        using var scope = root.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<FlowEventCatchHandler>();
        var definition = new ProcessDefinition();
        definition.Elements.Add(new UserTask { Name = "work" });
        definition.Elements.Add(new FlowEvent {
            Name = "payment",
            Position = EventPosition.IntermediateCatch,
            Definition = new Message { Name = "paid" },
        });
        var snapshot = new ProcessSnapshot {
            Process = new SchemataProcess { CanonicalName = "processes/p1" },
            Tokens = [],
            Transitions = [],
        };
        var unitOfWork = Mock.Of<IUnitOfWork>(MockBehavior.Strict);
        var execution = new FlowExecutionContext(unitOfWork, scope.ServiceProvider) {
            CreateProcessAsync = (_, _) => throw new InvalidOperationException("Unexpected process creation."),
            CreateTokenAsync = (_, _) => throw new InvalidOperationException("Unexpected token creation."),
            PersistSnapshotAsync = (_, _) => throw new InvalidOperationException("Unexpected snapshot persistence."),
        };

        await handler.ArmAsync(Transition("work", waiting: false));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => handler.ArmAsync(Transition("payment", waiting: true)).AsTask());

        Assert.Contains(missing.ToString(), error.Message, StringComparison.Ordinal);

        FlowTransitionContext Transition(string state, bool waiting) => new() {
            Definition = definition,
            Snapshot = snapshot,
            Token = new TokenSnapshot {
                CanonicalName = "processes/p1/tokens/t1",
                ScopeName = string.Empty,
                StateName = state,
                Status = waiting ? "Waiting" : "Active",
                WaitingAtName = waiting ? state : null,
            },
            UnitOfWork = unitOfWork,
            Execution = execution,
        };
    }
}
