using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Flow.Foundation;
using Schemata.Flow.Foundation.Integration.Tests.Fixtures;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Builders;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Flow.StateMachine.Extensions;
using Schemata.Tests;
using Xunit;

namespace Schemata.Flow.Foundation.Integration.Tests;

public abstract class FlowIdempotencyShould
{
    private readonly IFlowIntegrationFixture _fixture;

    protected FlowIdempotencyShould(IFlowIntegrationFixture fixture) { _fixture = fixture; }

    [Fact]
    public async Task Reject_Exactly_One_Of_Two_Parallel_Starts_With_The_Same_Key() {
        var key = Guid.NewGuid().ToString("n");
        var outcomes = await Task.WhenAll(
            Task.Run(() => StartAsync(key)),
            Task.Run(() => StartAsync(key)));

        Assert.Single(outcomes, result => result.Process is not null);
        var failure = Assert.Single(outcomes, result => result.Error is not null).Error;
        Assert.True(failure is AlreadyExistsException or AbortedException, failure?.ToString());

        using var scope = _fixture.CreateScope();
        var processes = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcess>>();
        var winner = Assert.Single(await processes.ListAsync(query => query.Where(row =>
            row.DefinitionName == nameof(IdempotencyProcess) && row.IdempotencyKey == key)).ToListAsync());
        Assert.Equal(nameof(IdempotencyProcess), winner.DefinitionName);
    }

    [Fact]
    public async Task Reject_AnExistingLiveKey_BeforeCreatingAnotherProcess() {
        var key = Guid.NewGuid().ToString("n");
        var started = await StartAsync(key);
        Assert.Null(started.Error);
        Assert.NotNull(started.Process);

        var duplicate = await StartAsync(key);

        Assert.Null(duplicate.Process);
        Assert.IsType<AlreadyExistsException>(duplicate.Error);
        using var scope = _fixture.CreateScope();
        var processes = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcess>>();
        Assert.Equal(1, await processes.CountAsync(query => query.Where(row =>
            row.DefinitionName == nameof(IdempotencyProcess) && row.IdempotencyKey == key)));
    }

    [Fact]
    public async Task Release_Idempotency_Key_After_Terminal_Completion() {
        var key     = Guid.NewGuid().ToString("n");
        var started = await StartAsync(key);
        Assert.Null(started.Error);
        Assert.NotNull(started.Process);
        var process = started.Process;

        using (var scope = _fixture.CreateScope()) {
            var runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
            await runner.CompleteAsync(process, null, null, CancellationToken.None);
        }

        using (var scope = _fixture.CreateScope()) {
            var processes = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcess>>();
            var persisted = await processes.FindAsync([process.Uid]);
            Assert.NotNull(persisted);
            Assert.Null(persisted.IdempotencyKey);
            Assert.Equal(key, persisted.Annotations["schemata/flow/idempotency-key"]);
        }

        var restart = await StartAsync(key);
        Assert.NotNull(restart.Process);
    }

    [Fact]
    public async Task Concurrent_Recorder_Claims_Admit_Exactly_One_Task() {
        var intent = new FlowEffectIntent {
            RequestId = $"effect-{Guid.NewGuid():n}",
            Process = "processes/process",
            Token = "processes/process/tokens/token",
            Task = "task",
        };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = ClaimAsync();
        var second = ClaimAsync();
        release.SetResult();

        var claims = await Task.WhenAll(first, second).WaitAsync(deadline.Token);
        Assert.Single(claims, claim => !claim.IsExisting);
        Assert.Single(claims, claim => claim.IsExisting);
        Assert.All(claims, claim => Assert.Equal(intent.RequestId, claim.RequestId));
        Assert.Equal(1, await CountAsync<SchemataFlowEffectIntent>(row => row.RequestId == intent.RequestId));

        async Task<FlowEffectIntent> ClaimAsync() {
            await release.Task.WaitAsync(deadline.Token);
            using var scope = _fixture.CreateScope();
            var recorder = scope.ServiceProvider.GetRequiredService<IFlowEffectRecorder>();
            var processes = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcess>>();
            await using var transition = processes.Begin();
            return await recorder.RecordIntentAsync(intent, transition, deadline.Token);
        }
    }

    [Fact]
    public async Task Competing_Flow_Turns_Insert_Then_Replace_Only_The_Token_Binding() {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        switch (_fixture) {
            case LinqToDbFlowFixture linq: linq.CatchKinds.Add(FlowCatchKind.Message); break;
            case EfCoreFlowFixture ef: ef.CatchKinds.Add(FlowCatchKind.Message); break;
        }

        SchemataProcess process;
        var baseline = NewOrder();
        var first = NewOrder();
        var second = NewOrder();
        using (var setup = _fixture.CreateScope()) {
            var services = setup.ServiceProvider;
            var orders = services.GetRequiredService<IRepository<Order>>();
            await orders.AddRangeAsync([baseline, first, second], ct);
            await orders.CommitAsync(ct);
            await services.GetRequiredService<IProcessRegistry>().RegisterAsync<RebindingProcess>(ct: ct);
            process = await services.GetRequiredService<FlowRunner>().StartAsync(nameof(RebindingProcess), baseline, ct: ct);
        }

        var binding = await ReadAsync();
        var processBinding = Assert.Single(binding);
        Assert.Null(processBinding.Token);
        Assert.Equal(baseline.CanonicalName, processBinding.Source);

        var token = await ParkAsync();
        await RaceAsync(nameof(RebindingProcess.Select), first.CanonicalName!);
        var inserted = Assert.Single(await ReadAsync(), row => row.Token == token);
        Assert.Equal(first.CanonicalName, inserted.Source);

        Assert.Equal(token, await ParkAsync());
        await RaceAsync(nameof(RebindingProcess.Replace), second.CanonicalName!);
        var current = await ReadAsync();
        Assert.Equal(2, current.Count);
        var updated = Assert.Single(current, row => row.Token == token);
        Assert.Equal(inserted.Uid, updated.Uid);
        Assert.Equal(second.CanonicalName, updated.Source);
        var untouched = Assert.Single(current, row => row.Token is null);
        Assert.Equal(processBinding.Uid, untouched.Uid);
        Assert.Equal(baseline.CanonicalName, untouched.Source);

        async Task<string> ParkAsync() {
            using var scope = _fixture.CreateScope();
            var snapshot = await scope.ServiceProvider.GetRequiredService<FlowRunner>().CompleteAsync(process, null, null, ct);
            return Assert.Single(snapshot.Tokens).CanonicalName!;
        }

        async Task<System.Collections.Generic.List<SchemataProcessSource>> ReadAsync() {
            using var scope = _fixture.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcessSource>>();
            return await repository.ListAsync(q => q.Where(row => row.Process == process.CanonicalName && row.Name == "order"), ct).ToListAsync(ct);
        }

        async Task RaceAsync(string trigger, string source) {
            var rendezvous = new TwoWriterRendezvous();
            var outcomes = await Task.WhenAll(Task.Run(WriteAsync, ct), Task.Run(WriteAsync, ct));
            var winner = Assert.Single(outcomes, result => result.Snapshot is not null).Snapshot!;
            Assert.NotEmpty(winner.Transitions);
            var loser = Assert.Single(outcomes, result => result.Error is not null).Error;
            Assert.True(loser is AbortedException or FailedPreconditionException, loser?.ToString());

            async Task<(ProcessSnapshot? Snapshot, Exception? Error)> WriteAsync() {
                using var scope = _fixture.CreateScope();
                var runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
                await rendezvous.ArriveAsync(ct);
                try {
                    return (await runner.CorrelateAsync(process, trigger, (object)source, token, null, ct), null);
                } catch (Exception error) when (error is AbortedException or FailedPreconditionException) {
                    return (null, error);
                }
            }
        }

        static Order NewOrder() {
            var name = Guid.NewGuid().ToString("n");
            return new() { Name = name, CanonicalName = $"orders/{name}" };
        }
    }

    public sealed class RebindingProcess : ProcessDefinition
    {
        public UserTask First { get; set; } = null!;
        public UserTask Second { get; set; } = null!;
        public EndEvent Done { get; set; } = null!;
        public Message<string> Select { get; set; } = null!;
        public Message<string> Replace { get; set; } = null!;

        public RebindingProcess() {
            BindSource<Order>(projection: FlowSourceProjection.None);
            this.Start().Go(First);
            this.During(First).Await(this.On(Select).OnEnter(BindAsync).Go(Second));
            this.During(Second).Await(this.On(Replace).OnEnter(BindAsync).Go(Done));
        }

        private static async ValueTask BindAsync(FlowTaskContext context, CancellationToken ct) {
            var name = Assert.IsType<string>(context.Payload);
            var orders = context.GetRequiredService<IRepository<Order>>();
            var selected = await orders.SingleOrDefaultAsync(query => query.Where(order => order.CanonicalName == name), ct);
            await context.BindSourceAsync(Assert.IsType<Order>(selected), ct);
        }
    }

    private async Task<int> CountAsync<TEntity>(Expression<Func<TEntity, bool>> match)
        where TEntity : class {
        using var scope = _fixture.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<TEntity>>();
        return await repository.CountAsync(query => query.Where(match));
    }

    private async Task<StartOutcome> StartAsync(string key) {
        try {
            using var scope  = _fixture.CreateScope();
            var       runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
            var process = await runner.StartAsync(
                nameof(IdempotencyProcess),
                new() { IdempotencyKey = key },
                CancellationToken.None);
            return new(process, null);
        } catch (Exception ex) {
            return new(null, ex);
        }
    }

    private sealed record StartOutcome(SchemataProcess? Process, Exception? Error);
}

[Trait("Category", "Integration")]
public sealed class LinqToDbFlowIdempotencyShould : FlowIdempotencyShould, IClassFixture<LinqToDbFlowFixture>
{
    public LinqToDbFlowIdempotencyShould(LinqToDbFlowFixture fixture) : base(fixture) { }
}
