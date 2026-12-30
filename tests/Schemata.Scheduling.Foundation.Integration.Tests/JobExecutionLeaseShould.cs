using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Dispatch.Runtime;
using Schemata.Dispatch;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
public class JobExecutionLeaseShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scope_Disposal_Uses_Restored_Scope_State_And_Preserves_Operation_Failure(bool fail) {
        var disposed = new List<string?>();
        var operation = new InvalidOperationException("renewal");
        var cleanup = new InvalidOperationException("disposal");
        var store = new Mock<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
        store.Setup(s => s.TryRenewLeaseAsync(It.IsAny<SchemataJobExecution>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Returns(() => fail ? Task.FromException<bool>(operation) : Task.FromResult(true));
        await using var root = new ServiceCollection().AddSingleton(store.Object).AddSingleton(disposed)
            .AddScoped(_ => new ExecutionMarker())
            .AddScoped(provider => new DisposalProbe(provider.GetRequiredService<ExecutionMarker>(), disposed, fail ? cleanup : null))
            .AddSingleton<IMessageContextPropagator>(new MarkerPropagator())
            .BuildServiceProvider();
        var factory = new Mock<IMessageExecutionScopeFactory>();
        factory.Setup(f => f.CreateAsync(It.IsAny<MessageContext?>(), It.IsAny<CancellationToken>()))
            .Returns((MessageContext? _, CancellationToken _) => {
                var scope = root.CreateAsyncScope();
                scope.ServiceProvider.GetRequiredService<DisposalProbe>();
                return ValueTask.FromResult(new MessageExecutionScope(scope));
            });
        await using var lease = new JobExecutionLease<SchemataJob, SchemataJobExecution>(
            new MessageExecutionScopeRunner(factory.Object), new(new Dictionary<string, string?>()),
            new() { Uid = Guid.NewGuid(), LeaseExpireTime = DateTime.UtcNow.AddHours(1) },
            TimeSpan.FromHours(1), TimeProvider.System, new ActiveExecutionRegistry(), default);
        if (fail) {
            var error = await Assert.ThrowsAsync<AggregateException>(() => lease.ConfirmAsync(default));
            Assert.Same(operation, error.InnerExceptions[0]);
            Assert.Same(cleanup, error.InnerExceptions[1]);
        } else {
            await lease.ConfirmAsync(default);
        }
        Assert.Equal(["captured"], disposed);
    }

    private sealed class ExecutionMarker
    {
        public string? Value { get; set; }
    }

    private sealed class MarkerPropagator : IMessageContextPropagator
    {
        public void Capture(IDictionary<string, string?> items, IServiceProvider source) { }
        public ValueTask RestoreAsync(IReadOnlyDictionary<string, string?> items, IServiceProvider target, CancellationToken ct = default) {
            target.GetRequiredService<ExecutionMarker>().Value = "captured";
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DisposalProbe(ExecutionMarker marker, List<string?> disposed, Exception? error) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() {
            disposed.Add(marker.Value);
            if (marker.Value != "captured") return ValueTask.FromException(new InvalidOperationException("Scope state was not restored."));
            return error is not null ? ValueTask.FromException(error) : ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Confirmation_And_Terminal_Write_Restore_The_Persisted_Generic_Context_In_Fresh_Scopes() {
        var restored = new HashSet<IServiceProvider>();
        IServiceProvider? current = null;
        var propagator = new Mock<IMessageContextPropagator>();
        propagator.Setup(p => p.RestoreAsync(It.IsAny<IReadOnlyDictionary<string, string?>>(), It.IsAny<IServiceProvider>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyDictionary<string, string?> items, IServiceProvider services, CancellationToken _) => {
                Assert.Equal("persisted", items["custom.execution"]);
                Assert.True(restored.Add(services));
                current = services;
                return ValueTask.CompletedTask;
            });
        var store = new Mock<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
        store.Setup(s => s.TryRenewLeaseAsync(It.IsAny<SchemataJobExecution>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Returns(() => { Assert.NotNull(current); return Task.FromResult(true); });
        store.Setup(s => s.TrySettleAsync(It.IsAny<SchemataJobExecution>(), It.IsAny<CancellationToken>(), null))
            .Returns(() => { Assert.Equal(2, restored.Count); return Task.FromResult(true); });
        await using var services = new ServiceCollection().AddSingleton(store.Object).AddSingleton(propagator.Object).BuildServiceProvider();
        var execution = new SchemataJobExecution { Uid = Guid.NewGuid(), LeaseExpireTime = DateTime.UtcNow.AddHours(1),
            MessageContext = new() { ["custom.execution"] = "persisted" } };
        await using var lease = new JobExecutionLease<SchemataJob, SchemataJobExecution>(
            new MessageExecutionScopeRunner(new MessageExecutionScopeFactory(services.GetRequiredService<IServiceScopeFactory>())),
            new(execution.MessageContext ?? new()),
            execution, TimeSpan.FromHours(1), TimeProvider.System, new ActiveExecutionRegistry(), default);
        await lease.ConfirmAsync(default);
        Assert.True(await lease.TransitionAsync(selected => selected.TrySettleAsync(execution, default)));
        Assert.Equal(2, restored.Count);
    }
}
