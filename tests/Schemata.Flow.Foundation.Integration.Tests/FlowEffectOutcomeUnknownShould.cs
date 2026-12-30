using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Entity.Repository;
using Schemata.Flow.Foundation.Integration.Tests.Fixtures;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Builders;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;

namespace Schemata.Flow.Foundation.Integration.Tests;

public abstract class FlowEffectOutcomeUnknownShould
{
    protected abstract IFlowIntegrationFixture CreateFixture(
        OutcomeUnknownTracker tracker,
        Action<IServiceCollection>? configure = null);

    [Trait("Layer", "Component")]
    [Fact]
    public async Task Persist_Outcome_Unknown_Across_Outer_Rollback_And_Block_Duplicate_Retry() {
        var tracker  = new OutcomeUnknownTracker { ThrowOutcomeUnknown = true };
        var fixture  = CreateFixture(tracker);
        var lifetime = (IAsyncLifetime)fixture;
        await lifetime.InitializeAsync();
        try {
            var order   = await SeedOrderAsync(fixture);
            var process = await StartAsync<OutcomeUnknownEffectProcess>(fixture, order);

            await Assert.ThrowsAsync<FlowEffectOutcomeUnknownException>(() => CompleteAsync(fixture, process));

            Assert.Equal(1, tracker.FirstCalls);
            Assert.Equal("Review", (await TokenRowAsync(fixture, process)).StateName);
            Assert.Equal("before", (await OrderRowAsync(fixture, order.Uid)).TaskValue);

            var intent = Assert.Single(await IntentRowsAsync(fixture));
            Assert.Equal(FlowEffectState.OutcomeUnknown, intent.State);

            tracker.ThrowOutcomeUnknown = false;
            await Assert.ThrowsAsync<FlowEffectOutcomeUnknownException>(() => CompleteAsync(fixture, process));

            Assert.Equal(1, tracker.FirstCalls);
            Assert.Equal("Review", (await TokenRowAsync(fixture, process)).StateName);
            var persisted = Assert.Single(await IntentRowsAsync(fixture));
            Assert.Equal(FlowEffectState.OutcomeUnknown, persisted.State);
        } finally { await lifetime.DisposeAsync(); }
    }

    [Trait("Layer", "Component")]
    [Fact]
    public async Task Skip_Completed_Effect_And_Complete_Second_Step_After_Outer_Rollback() {
        var tracker  = new OutcomeUnknownTracker { FailGateOnce = true };
        var fixture  = CreateFixture(tracker);
        var lifetime = (IAsyncLifetime)fixture;
        await lifetime.InitializeAsync();
        try {
            var order   = await SeedOrderAsync(fixture);
            var process = await StartAsync<TwoStepRollbackProcess>(fixture, order);

            await Assert.ThrowsAsync<InvalidOperationException>(() => CompleteAsync(fixture, process));

            Assert.Equal(1, tracker.FirstCalls);
            Assert.Equal(0, tracker.SecondCalls);
            Assert.Equal("Review", (await TokenRowAsync(fixture, process)).StateName);
            Assert.Equal("before", (await OrderRowAsync(fixture, order.Uid)).TaskValue);

            var firstIntent = Assert.Single(await IntentRowsAsync(fixture));
            Assert.Equal(FlowEffectState.Completed, firstIntent.State);

            var completed = await CompleteAsync(fixture, process);

            Assert.Equal(1, tracker.FirstCalls);
            Assert.Equal(1, tracker.SecondCalls);
            Assert.Equal("Completed", completed.Process.State);

            var intents = (await IntentRowsAsync(fixture)).OrderBy(row => row.RequestId, StringComparer.Ordinal).ToList();
            Assert.Equal(2, intents.Count);
            Assert.All(intents, row => Assert.Equal(FlowEffectState.Completed, row.State));
        } finally { await lifetime.DisposeAsync(); }
    }

    [Trait("Layer", "Component")]
    [Fact]
    public async Task Forward_Request_Id_And_Complete_Without_An_Effect_Recorder() {
        var tracker  = new OutcomeUnknownTracker();
        var fixture  = CreateFixture(tracker, services => services.RemoveAll<IFlowEffectRecorder>());
        var lifetime = (IAsyncLifetime)fixture;
        await lifetime.InitializeAsync();
        try {
            var order    = await SeedOrderAsync(fixture);
            var process  = await StartAsync<OutcomeUnknownEffectProcess>(fixture, order);
            var entered  = await CompleteAsync(fixture, process);

            Assert.Equal(1, tracker.FirstCalls);
            Assert.False(string.IsNullOrWhiteSpace(tracker.LastRequestId));
            Assert.Equal("Call", Assert.Single(entered.Tokens).StateName);
            Assert.Equal("mutated-before-unknown", (await OrderRowAsync(fixture, order.Uid)).TaskValue);

            var completed = await CompleteAsync(fixture, process);
            Assert.Equal("Completed", completed.Process.State);
            Assert.Empty(await IntentRowsAsync(fixture));
        } finally { await lifetime.DisposeAsync(); }
    }

    [Trait("Layer", "Component")]
    [Fact]
    public async Task Settle_Unknown_Outcome_From_Called_Subprocess_After_Outer_Rollback() {
        var tracker  = new OutcomeUnknownTracker { ThrowOutcomeUnknown = true };
        var fixture  = CreateFixture(tracker);
        var lifetime = (IAsyncLifetime)fixture;
        await lifetime.InitializeAsync();
        try {
            using (var scope = fixture.CreateScope()) {
                var registry = scope.ServiceProvider.GetRequiredService<IProcessRegistry>();
                await registry.RegisterAsync<CalledUnknownEffectChildProcess>(FlowConstants.Engines.Bpmn);
                await registry.RegisterAsync<CallingUnknownEffectParentProcess>(FlowConstants.Engines.Bpmn);
            }

            SchemataProcess process;
            using (var scope = fixture.CreateScope()) {
                process = await scope.ServiceProvider.GetRequiredService<FlowRunner>()
                    .StartAsync(nameof(CallingUnknownEffectParentProcess), null, null, CancellationToken.None);
            }

            await Assert.ThrowsAsync<FlowEffectOutcomeUnknownException>(() => CompleteAsync(fixture, process));

            Assert.Equal(1, tracker.FirstCalls);
            Assert.Equal("Review", (await TokenRowAsync(fixture, process)).StateName);
            var intent = Assert.Single(await IntentRowsAsync(fixture));
            Assert.Equal(FlowEffectState.OutcomeUnknown, intent.State);
        } finally { await lifetime.DisposeAsync(); }
    }

    private static async Task<Order> SeedOrderAsync(IFlowIntegrationFixture fixture) {
        using var scope      = fixture.CreateScope();
        var       repository = scope.ServiceProvider.GetRequiredService<IRepository<Order>>();
        var order = new Order {
            Uid           = Guid.NewGuid(),
            Name          = Guid.NewGuid().ToString("n"),
            CanonicalName = $"orders/{Guid.NewGuid():n}",
            Timestamp     = Guid.NewGuid(),
            State         = "new",
            TaskValue     = "before",
        };
        await repository.AddAsync(order);
        await repository.CommitAsync();
        return order;
    }

    private static async Task<SchemataProcess> StartAsync<TProcess>(IFlowIntegrationFixture fixture, Order order)
        where TProcess : ProcessDefinition {
        using var scope = fixture.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IProcessRegistry>().RegisterAsync<TProcess>();
        var current = await scope.ServiceProvider.GetRequiredService<IRepository<Order>>().FindAsync([order.Uid]);
        Assert.NotNull(current);
        var runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
        return await runner.StartAsync(typeof(TProcess).Name, current, null, null, CancellationToken.None);
    }

    private static async Task<ProcessSnapshot> CompleteAsync(IFlowIntegrationFixture fixture, SchemataProcess process) {
        using var scope  = fixture.CreateScope();
        var       runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
        return await runner.CompleteAsync(process, null, null, CancellationToken.None);
    }

    private static async Task<List<SchemataFlowEffectIntent>> IntentRowsAsync(IFlowIntegrationFixture fixture) {
        using var scope      = fixture.CreateScope();
        var       repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataFlowEffectIntent>>();
        var       rows       = new List<SchemataFlowEffectIntent>();
        await foreach (var row in repository.ListAsync<SchemataFlowEffectIntent>(query => query)) {
            rows.Add(row);
        }

        return rows;
    }

    private static async Task<SchemataProcessToken> TokenRowAsync(IFlowIntegrationFixture fixture, SchemataProcess process) {
        using var scope      = fixture.CreateScope();
        var       repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcessToken>>();
        var token = await repository.FirstOrDefaultAsync(
            query => query.Where(row => row.Process == process.CanonicalName && row.State == "Active"));
        Assert.NotNull(token);
        return token;
    }

    private static async Task<Order> OrderRowAsync(IFlowIntegrationFixture fixture, Guid uid) {
        using var scope      = fixture.CreateScope();
        var       repository = scope.ServiceProvider.GetRequiredService<IRepository<Order>>();
        var       order      = await repository.FindAsync([uid]);
        Assert.NotNull(order);
        return order;
    }

    public sealed class OutcomeUnknownTracker
    {
        public bool    ThrowOutcomeUnknown { get; set; }
        public bool    FailGateOnce        { get; set; }
        public int     FirstCalls          { get; set; }
        public int     SecondCalls         { get; set; }
        public string? LastRequestId       { get; set; }
    }

    private sealed class OutcomeUnknownEffectProcess : ProcessDefinition
    {
        public OutcomeUnknownEffectProcess() {
            BindSource<Order>(projection: FlowSourceProjection.None);
            this.Start().Go(Review);
            this.During(Review).Go(Call);
            this.During(Call).OnEnter<Order>(ExecuteAsync).End();
        }

        public UserTask Review { get; init; } = null!;
        public UserTask Call   { get; init; } = null!;

        private static ValueTask ExecuteAsync(FlowTaskContext context, Order order, CancellationToken ct) {
            ct.ThrowIfCancellationRequested();
            order.TaskValue = "mutated-before-unknown";
            var tracker = context.GetRequiredService<OutcomeUnknownTracker>();
            tracker.FirstCalls++;
            tracker.LastRequestId = context.RequestId;
            if (tracker.ThrowOutcomeUnknown) {
                context.ReportOutcomeUnknown();
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class CalledUnknownEffectChildProcess : ProcessDefinition
    {
        public CalledUnknownEffectChildProcess() {
            var start = new FlowEvent { Name = "child-start", Position = EventPosition.Start };
            var effect = new ProcedureTask {
                Name = "child-effect",
                Body = (context, ct) => {
                    ct.ThrowIfCancellationRequested();
                    var tracker = context.GetRequiredService<OutcomeUnknownTracker>();
                    tracker.FirstCalls++;
                    tracker.LastRequestId = context.RequestId;
                    if (tracker.ThrowOutcomeUnknown) {
                        context.ReportOutcomeUnknown();
                    }

                    return ValueTask.CompletedTask;
                },
            };
            var end = new FlowEvent { Name = "child-end", Position = EventPosition.End };
            Elements.AddRange([start, effect, end]);
            Flows.Add(new() { Source = start, Target  = effect });
            Flows.Add(new() { Source = effect, Target = end });
        }
    }

    private sealed class CallingUnknownEffectParentProcess : ProcessDefinition
    {
        public CallingUnknownEffectParentProcess() {
            var start  = new FlowEvent { Name = "parent-start", Position = EventPosition.Start };
            var review = new UserTask { Name = "Review" };
            var call   = new CallActivity { Name = "invoke-child", CalledElement = nameof(CalledUnknownEffectChildProcess) };
            var end    = new FlowEvent { Name = "parent-end", Position = EventPosition.End };
            Elements.AddRange([start, review, call, end]);
            Flows.Add(new() { Source = start, Target  = review });
            Flows.Add(new() { Source = review, Target = call });
            Flows.Add(new() { Source = call, Target   = end });
        }
    }

    private sealed class TwoStepRollbackProcess : ProcessDefinition
    {
        public TwoStepRollbackProcess() {
            BindSource<Order>(projection: FlowSourceProjection.None);
            First.Body  = ExecuteFirstAsync;
            Second.Body = ExecuteSecondAsync;
            this.Start().Go(Review);
            this.During(Review).Go(First);
            this.During(First).Decide(
                this.When(new GateCondition()).Go(Second),
                this.Otherwise().Go(Second));
            this.During(Second).End();
        }

        public UserTask      Review { get; init; } = null!;
        public ProcedureTask First  { get; init; } = null!;
        public ProcedureTask Second { get; init; } = null!;

        private static ValueTask ExecuteFirstAsync(FlowTaskContext context, CancellationToken ct) {
            ct.ThrowIfCancellationRequested();
            context.GetRequiredService<OutcomeUnknownTracker>().FirstCalls++;
            return ValueTask.CompletedTask;
        }

        private static ValueTask ExecuteSecondAsync(FlowTaskContext context, CancellationToken ct) {
            ct.ThrowIfCancellationRequested();
            context.GetRequiredService<OutcomeUnknownTracker>().SecondCalls++;
            return ValueTask.CompletedTask;
        }

        private sealed class GateCondition : IConditionExpression
        {
            public ValueTask<bool> Evaluate(FlowConditionContext context) {
                var tracker = context.Execution.Services.GetRequiredService<OutcomeUnknownTracker>();
                if (tracker.FailGateOnce) {
                    tracker.FailGateOnce = false;
                    throw new InvalidOperationException("Simulated outer rollback after first completed effect.");
                }

                return ValueTask.FromResult(true);
            }
        }
    }
}

public sealed class EfCoreFlowEffectOutcomeUnknownShould : FlowEffectOutcomeUnknownShould
{
    protected override IFlowIntegrationFixture CreateFixture(
        OutcomeUnknownTracker tracker,
        Action<IServiceCollection>? configure = null
    ) {
        return new EfCoreFlowFixture { ConfigureServices = services => {
            services.AddSingleton(tracker);
            configure?.Invoke(services);
        } };
    }
}

public sealed class LinqToDbFlowEffectOutcomeUnknownShould : FlowEffectOutcomeUnknownShould
{
    protected override IFlowIntegrationFixture CreateFixture(
        OutcomeUnknownTracker tracker,
        Action<IServiceCollection>? configure = null
    ) {
        return new LinqToDbFlowFixture { ConfigureServices = services => {
            services.AddSingleton(tracker);
            configure?.Invoke(services);
        } };
    }
}
