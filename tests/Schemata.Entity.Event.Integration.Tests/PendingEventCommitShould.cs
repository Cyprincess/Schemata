using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository.Advisors;
using Schemata.Event.Skeleton;
using Xunit;
using Schemata.Entity.Repository;

namespace Schemata.Entity.Event.Integration.Tests;

[Trait("Layer", "Integration")]
public class PendingEventCommitShould
{
    [Fact]
    public async Task Publish_Failure_Is_Reported_After_The_Only_Committed_Write() {
        await using var host = await CreateHostAsync();
        var publishFailure = new InvalidOperationException("broker unavailable after commit");

        // 1. ValidateAsync on the candidate entity returns policy result without writing or publishing.
        var candidate = NewEventProcess();
        candidate.Raise(new PendingNotice("validated-only"));
        using (var validateScope = host.Root.CreateScope()) {
            var mutation = validateScope.ServiceProvider.GetRequiredService<IResourceMutation<EventProcess>>();
            Assert.Equal(AdviseResult.Continue, await mutation.ValidateAsync(candidate, Operations.Create));
            host.Recorder.BlockEventProcessAdds = true;
            Assert.Equal(AdviseResult.Block, await mutation.ValidateAsync(candidate, Operations.Create));
            host.Recorder.BlockEventProcessAdds = false;
        }

        Assert.Equal(0, await CountEventProcessesAsync(host));
        Assert.Equal(0, host.Bus.Attempts);

        // 2. RollbackAsync persists zero rows and publishes nothing.
        var rolledBack = NewEventProcess();
        rolledBack.Raise(new PendingNotice("rolled-back"));
        using (var rollbackScope = host.Root.CreateScope()) {
            var repository = rollbackScope.ServiceProvider.GetRequiredService<IRepository<EventProcess>>();
            var mutation   = rollbackScope.ServiceProvider.GetRequiredService<IResourceMutation<EventProcess>>();
            await using var tx = repository.Begin();
            Assert.Equal(MutationResult.Applied, await mutation.CreateAsync(rolledBack, tx));
            Assert.Equal(0, host.Bus.Attempts);
            await tx.RollbackAsync();
        }

        Assert.Equal(0, await CountEventProcessesAsync(host));
        Assert.Equal(0, host.Bus.Attempts);

        // 3. CommitAsync commits once, drains buffer, calls bus once (UseEvent called twice deduplicates),
        //    and propagates the exact publish exception without undoing or replaying the committed write.
        var entity = NewEventProcess();
        entity.Raise(new PendingNotice("first"));
        entity.Raise(new PendingNotice("second"));
        host.Bus.Failure = publishFailure;

        using (var scope = host.Root.CreateScope()) {
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<EventProcess>>();
            var mutation   = scope.ServiceProvider.GetRequiredService<IResourceMutation<EventProcess>>();
            await using var transaction = repository.Begin();

            Assert.Equal(MutationResult.Applied, await mutation.CreateAsync(entity, transaction));
            Assert.Equal(0, host.Bus.Attempts);

            var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.CommitAsync());
            Assert.Same(publishFailure, thrown);
        }

        using (var verifyScope = host.Root.CreateScope()) {
            var repository = verifyScope.ServiceProvider.GetRequiredService<IRepository<EventProcess>>();
            var rows       = await repository.ListAsync<EventProcess>(null).ToListAsync();
            var stored     = Assert.Single(rows);
            Assert.Equal(entity.CanonicalName, stored.CanonicalName);
        }

        Assert.Equal(1, host.Bus.Attempts);
        Assert.Equal(0, entity.PendingCount);
        Assert.Equal(new PendingNotice("first"), host.Bus.LastAttempt);
    }

    private static EventProcess NewEventProcess() => new() { Name = Guid.NewGuid().ToString("N") };

    private static async Task<int> CountEventProcessesAsync(Host host) {
        using var scope      = host.Root.CreateScope();
        var       repository = scope.ServiceProvider.GetRequiredService<IRepository<EventProcess>>();
        return await repository.CountAsync<EventProcess>(null);
    }

    [Schemata.Abstractions.Entities.PrimaryKey(nameof(Uid))]
    [CanonicalName("messages/{message}")]
    public sealed class EventProcess : IIdentifier, ICanonicalName, IHasPendingEvents
    {
        private readonly Queue<IEvent> _pending = new();

        public Guid Uid { get; set; }
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
        public int PendingCount => _pending.Count;

        public void Raise(IEvent @event) => _pending.Enqueue(@event);

        public IReadOnlyList<IEvent> DequeuePendingEvents() {
            var drained = _pending.ToArray();
            _pending.Clear();
            return drained;
        }
    }

    private static async Task<Host> CreateHostAsync() {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var recorder = new Recorder();
        var bus = new RecordingEventBus();
        var services = new ServiceCollection();
        services.AddSingleton(recorder);
        services.AddSingleton<IEventBus>(bus);
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<EventProcess>, BlockingEventProcessAddAdvisor>());
        services.AddDbContextFactory<TestDbContext>(opts => opts.UseSqlite(connection)
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<EventProcess, EfCoreRepository<TestDbContext, EventProcess>>().UseEvent().UseEvent();
        var root = services.BuildServiceProvider();
        await using (var scope = root.CreateAsyncScope()) {
            await scope.ServiceProvider.GetRequiredService<TestDbContext>().Database.EnsureCreatedAsync();
        }
        return new(connection, root, recorder, bus);
    }

    private sealed class TestDbContext(DbContextOptions<TestDbContext> options) : DbContext(options)
    {
        public DbSet<EventProcess> Messages => Set<EventProcess>();
    }

    private sealed class Recorder
    {
        public bool BlockEventProcessAdds { get; set; }
    }

    private sealed record PendingNotice(string Label) : IEvent;

    private sealed class RecordingEventBus : IEventBus
    {
        public int Attempts { get; private set; }

        public Exception? Failure { get; set; }

        public IEvent? LastAttempt { get; private set; }

        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken ct = default)
            where TEvent : IEvent {
            Attempts++;
            LastAttempt = @event;
            if (Failure is not null) {
                return Task.FromException(Failure);
            }

            return Task.CompletedTask;
        }

        public Task PublishAsync<TEvent>(TEvent @event, IReadOnlyDictionary<string, string> correlation, CancellationToken ct = default)
            where TEvent : IEvent => PublishAsync(@event, ct);

        public Task PublishAsync<TEvent>(TEvent @event, object sourceEntity, CancellationToken ct = default)
            where TEvent : IEvent => PublishAsync(@event, ct);

        public Task PublishAsync<TEvent>(TEvent @event, object sourceEntity, IReadOnlyDictionary<string, string> correlation, CancellationToken ct = default)
            where TEvent : IEvent => PublishAsync(@event, ct);
    }

    private sealed class Host(SqliteConnection connection, ServiceProvider root, Recorder recorder, RecordingEventBus bus) : IAsyncDisposable
    {
        public ServiceProvider Root { get; } = root;

        public Recorder Recorder { get; } = recorder;

        public RecordingEventBus Bus { get; } = bus;

        public async ValueTask DisposeAsync() {
            await Root.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private sealed class BlockingEventProcessAddAdvisor(Recorder recorder) : IRepositoryAddAdvisor<EventProcess>
    {
        public int Order => int.MaxValue;

        public Task<AdviseResult> AdviseAsync(
            AdviceContext             context,
            IRepository<EventProcess> repository,
            EventProcess              entity,
            MutationOptions           options,
            CancellationToken         ct
        ) {
            return Task.FromResult(recorder.BlockEventProcessAdds ? AdviseResult.Block : AdviseResult.Continue);
        }
    }

}
