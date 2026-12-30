using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Flow.Skeleton;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Flow.Foundation;
using Schemata.Flow.Foundation.Integration.Tests.Fixtures;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;

namespace Schemata.Flow.Foundation.Integration.Tests;

public abstract class FlowEffectRecoveryShould
{
    protected abstract IFlowIntegrationFixture CreateFixture(FakeExternalSystem external,
        Action<IServiceCollection>? configure = null);

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Rejected_Durable_Claim_Never_Invokes_The_External_Task() {
        var external = new FakeExternalSystem();
        var fixture = CreateFixture(external, services =>
            services.AddSingleton<IRepositoryAddAdvisor<SchemataFlowEffectIntent>, RejectClaim>());
        var lifetime = (IAsyncLifetime)fixture;
        await lifetime.InitializeAsync();
        try {
            var process = await StartAsync(fixture, await SeedAsync(fixture));

            await Assert.ThrowsAsync<FailedPreconditionException>(() => CompleteAsync(fixture, process));

            Assert.Equal(0, external.Sends);
            Assert.Empty(await IntentRowsAsync(fixture));
            Assert.Equal("Review", (await TokenRowAsync(fixture, process)).StateName);
        } finally {
            await lifetime.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Unknown_Completion_Keeps_The_Durable_Claim_And_Blocks_Replay() {
        var external = new FakeExternalSystem();
        var fixture = CreateFixture(external, services =>
            services.AddSingleton<IRepositoryUpdateAdvisor<SchemataFlowEffectIntent>, RejectCompletion>());
        var lifetime = (IAsyncLifetime)fixture;
        await lifetime.InitializeAsync();
        try {
            var process = await StartAsync(fixture, await SeedAsync(fixture));

            await Assert.ThrowsAsync<FailedPreconditionException>(() => CompleteAsync(fixture, process));
            var recorded = Assert.Single(await IntentRowsAsync(fixture));
            Assert.Equal(FlowEffectState.Recorded, recorded.State);

            await Assert.ThrowsAsync<FlowEffectOutcomeUnknownException>(() => CompleteAsync(fixture, process));
            Assert.Equal($"send:{recorded.RequestId}", Assert.Single(external.Observed));
            Assert.Equal("Review", (await TokenRowAsync(fixture, process)).StateName);
        } finally {
            await lifetime.DisposeAsync();
        }
    }

    private sealed class RejectCompletion : IRepositoryUpdateAdvisor<SchemataFlowEffectIntent>
    {
        public int Order => 50_000_000;

        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataFlowEffectIntent> repository,
            SchemataFlowEffectIntent entity, MutationOptions options, CancellationToken ct) =>
            Task.FromResult(entity.State == FlowEffectState.Completed ? AdviseResult.Handle : AdviseResult.Continue);
    }

    private sealed class RejectClaim : IRepositoryAddAdvisor<SchemataFlowEffectIntent>
    {
        public int Order => 50_000_000;

        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataFlowEffectIntent> repository,
            SchemataFlowEffectIntent entity, MutationOptions options, CancellationToken ct) =>
            Task.FromResult(AdviseResult.Handle);
    }

    [Trait("Layer", "Component")]
    [Fact]
    public async Task Query_By_Request_Id_Confirms_The_Effect_Without_A_Second_Call() {
        var external = new FakeExternalSystem { Queryable = true };
        var fixture  = CreateFixture(external);
        var lifetime = (IAsyncLifetime)fixture;
        await lifetime.InitializeAsync();
        try {
            var process = await StartAsync(fixture, await SeedAsync(fixture));

            external.FailNextCommitOnce();
            await Assert.ThrowsAsync<InvalidOperationException>(() => CompleteAsync(fixture, process));

            var persisted = Assert.Single(await IntentRowsAsync(fixture));
            Assert.Equal(FlowEffectState.Completed, persisted.State);
            Assert.Equal("Review", (await TokenRowAsync(fixture, process)).StateName);

            await CompleteAsync(fixture, process);

            var send = Assert.Single(external.Observed, entry => entry.StartsWith("send:", StringComparison.Ordinal));
            var queries = external.Observed.Where(entry => entry.StartsWith("query:", StringComparison.Ordinal)).ToList();
            Assert.Single(queries);
            Assert.Equal(send["send:".Length..], queries[0]["query:".Length..]);
            Assert.Equal(1, external.Sends);
            Assert.Equal(1, external.Applied);

            var intent = Assert.Single(await IntentRowsAsync(fixture));
            Assert.Equal(send["send:".Length..], intent.RequestId);
            Assert.Equal(FlowEffectState.Completed, intent.State);
            Assert.Equal($"Enter_{new ExternalEffectProcess().Call.Name}", intent.Task);

            var finished = await CompleteAsync(fixture, process);
            Assert.Equal("Completed", finished.Process.State);
        } finally { await lifetime.DisposeAsync(); }
    }

    [Trait("Layer", "Component")]
    [Fact]
    public async Task Resend_With_Same_Request_Id_Is_Deduped_By_The_Receiver() {
        var external = new FakeExternalSystem { Dedupes = true };
        var fixture  = CreateFixture(external);
        var lifetime = (IAsyncLifetime)fixture;
        await lifetime.InitializeAsync();
        try {
            var process = await StartAsync(fixture, await SeedAsync(fixture));

            external.FailNextCommitOnce();
            await Assert.ThrowsAsync<InvalidOperationException>(() => CompleteAsync(fixture, process));

            var persisted = Assert.Single(await IntentRowsAsync(fixture));
            Assert.Equal(FlowEffectState.Completed, persisted.State);

            await CompleteAsync(fixture, process);

            var send = Assert.Single(external.Observed, entry => entry.StartsWith("send:", StringComparison.Ordinal));
            Assert.Equal(1, external.Sends);
            Assert.Equal(1, external.Applied);

            var intent = Assert.Single(await IntentRowsAsync(fixture));
            Assert.Equal(send["send:".Length..], intent.RequestId);
            Assert.Equal(FlowEffectState.Completed, intent.State);
        } finally { await lifetime.DisposeAsync(); }
    }

    [Trait("Layer", "Component")]
    [Fact]
    public async Task Resend_Under_Response_Loss_Does_Not_Duplicate_The_Deduped_Effect() {
        var external = new FakeExternalSystem { Dedupes = true, Indeterminate = true };
        var fixture  = CreateFixture(external);
        var lifetime = (IAsyncLifetime)fixture;
        await lifetime.InitializeAsync();
        try {
            var process = await StartAsync(fixture, await SeedAsync(fixture));

            await Assert.ThrowsAsync<FlowEffectOutcomeUnknownException>(() => CompleteAsync(fixture, process));

            Assert.Equal(1, external.Applied);
            var persisted = Assert.Single(await IntentRowsAsync(fixture));
            Assert.Equal(FlowEffectState.OutcomeUnknown, persisted.State);
            Assert.Equal("Review", (await TokenRowAsync(fixture, process)).StateName);

            external.Indeterminate = false;
            await Assert.ThrowsAsync<FlowEffectOutcomeUnknownException>(() => CompleteAsync(fixture, process));

            var send = Assert.Single(external.Observed, entry => entry.StartsWith("send:", StringComparison.Ordinal));
            Assert.Equal(1, external.Sends);
            Assert.Equal(1, external.Applied);
            var intent = Assert.Single(await IntentRowsAsync(fixture));
            Assert.Equal(send["send:".Length..], intent.RequestId);
            Assert.Equal(FlowEffectState.OutcomeUnknown, intent.State);
            Assert.Equal("Review", (await TokenRowAsync(fixture, process)).StateName);
        } finally { await lifetime.DisposeAsync(); }
    }

    [Trait("Layer", "Component")]
    [Fact]
    public async Task Report_Outcome_Unknown_When_The_Receiver_Supports_Neither_Query_Nor_Dedupe() {
        var external = new FakeExternalSystem { Indeterminate = true };
        var fixture  = CreateFixture(external);
        var lifetime = (IAsyncLifetime)fixture;
        await lifetime.InitializeAsync();
        try {
            var process = await StartAsync(fixture, await SeedAsync(fixture));

            var exception = await Assert.ThrowsAsync<FlowEffectOutcomeUnknownException>(
                () => CompleteAsync(fixture, process));

            var reason = exception.Details?.OfType<ErrorInfoDetail>().FirstOrDefault()?.Reason;
            Assert.Equal(FlowConstants.ErrorReasons.FlowEffectOutcomeUnknown, reason);

            var persisted = Assert.Single(await IntentRowsAsync(fixture));
            Assert.Equal(FlowEffectState.OutcomeUnknown, persisted.State);
            Assert.Equal("Review", (await TokenRowAsync(fixture, process)).StateName);
            Assert.Equal(1, external.Applied);

            external.Indeterminate = false;
            await Assert.ThrowsAsync<FlowEffectOutcomeUnknownException>(() => CompleteAsync(fixture, process));

            Assert.Equal(1, external.Applied);
            var intent = Assert.Single(await IntentRowsAsync(fixture));
            Assert.Equal(FlowEffectState.OutcomeUnknown, intent.State);
        } finally { await lifetime.DisposeAsync(); }
    }

    private static async Task<Order> SeedAsync(IFlowIntegrationFixture fixture) {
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

    private static async Task<SchemataProcess> StartAsync(IFlowIntegrationFixture fixture, Order order) {
        using var scope = fixture.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IProcessRegistry>().RegisterAsync<ExternalEffectProcess>();
        var current = await scope.ServiceProvider.GetRequiredService<IRepository<Order>>().FindAsync([order.Uid]);
        Assert.NotNull(current);
        var runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
        return await runner.StartAsync(typeof(ExternalEffectProcess).Name, current, null, null, CancellationToken.None);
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
        var       token = await repository.FirstOrDefaultAsync(
            query => query.Where(row => row.Process == process.CanonicalName && row.State == "Active"));
        Assert.NotNull(token);
        return token;
    }

    protected sealed class CrashAfterCallAdvisor(FakeExternalSystem external) : IFlowTransitionAdvisor
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(
            AdviceContext         context,
            FlowTransitionContext target,
            CancellationToken     ct = default
        ) {
            if (external.ConsumeCrash()) {
                throw new InvalidOperationException("Simulated crash between the external call and the state commit.");
            }

            return Task.FromResult(AdviseResult.Continue);
        }
    }
}
