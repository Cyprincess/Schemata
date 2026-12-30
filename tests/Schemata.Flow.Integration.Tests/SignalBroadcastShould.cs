using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Flow.Foundation;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Integration.Tests.Fixtures;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Resource.Skeleton.Commands;
using Xunit;

namespace Schemata.Flow.Integration.Tests;

[Trait("Category", "Integration")]
public class SignalBroadcastShould : IAsyncLifetime
{
    private readonly EfCoreFlowFixture fixture = new();

    public Task InitializeAsync() => fixture.InitializeAsync();

    public Task DisposeAsync() => fixture.DisposeAsync();

    private const string SignalName = "broadcast-signal";

    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(50);

    [Fact]
    public async Task ReportOneFailedTarget_AndStillCommitTheOthers() {
        fixture.CatchKinds.Add(FlowCatchKind.Signal);
        var concurrency = fixture.FlowOptions.SignalBroadcastConcurrency;
        fixture.FlowOptions.SignalBroadcastConcurrency = 1;

        var processes = await StartWaitingProcessesAsync(3);

        // Results come back ordered by canonical name, so the failure is armed on whichever process
        // sorts into the middle.
        var ordered = processes.OrderBy(p => p.CanonicalName, StringComparer.Ordinal).ToList();
        var failing = ordered[1].CanonicalName!;
        fixture.FailingProcesses.Add(failing);

        try {
            var results = await BroadcastAsync();

            Assert.Equal(3, results.Count);
            Assert.Equal(
                [SignalDeliveryStatus.Delivered, SignalDeliveryStatus.Failed, SignalDeliveryStatus.Delivered],
                results.Select(r => r.Status));
            Assert.Equal(ordered.Select(p => p.CanonicalName), results.Select(r => r.ProcessCanonicalName));
            Assert.NotNull(results[1].Error);

            // The siblings' transitions are committed, and the failed one rolled back to its catch.
            Assert.Null(await ReadWaitingAtAsync(ordered[0].CanonicalName!));
            Assert.Equal("signal-catch", await ReadWaitingAtAsync(ordered[1].CanonicalName!));
            Assert.Null(await ReadWaitingAtAsync(ordered[2].CanonicalName!));
        } finally {
            fixture.FailingProcesses.Remove(failing);
            fixture.FlowOptions.SignalBroadcastConcurrency = concurrency;
        }
    }
    [Fact]
    public async Task DeliverToActiveBoundaryHost_WhenNoTokenWaits() {
        fixture.CatchKinds.Add(FlowCatchKind.Signal);

        var definition = $"{nameof(BoundarySignalProcess)}-{Guid.NewGuid():n}";
        using (var scope = fixture.CreateScope()) {
            var registry = scope.ServiceProvider.GetRequiredService<IProcessRegistry>();
            await registry.RegisterAsync(new() {
                Name           = definition,
                Engine         = FlowConstants.Engines.StateMachine,
                DefinitionType = typeof(BoundarySignalProcess),
            });
        }

        SchemataProcess process;
        using (var scope = fixture.CreateScope()) {
            var runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
            process = await runner.StartAsync(definition, null, CancellationToken.None);
        }

        Assert.Null(await ReadWaitingAtAsync(process.CanonicalName!));

        IReadOnlyList<SignalDeliveryResult> results;
        using (var scope = fixture.CreateScope()) {
            var runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
            results = await runner.ThrowSignalAsync(
                BoundarySignalProcess.SignalName, (string?)null, null, null, CancellationToken.None);
        }

        var result = Assert.Single(results);
        Assert.Equal(process.CanonicalName, result.ProcessCanonicalName);
        Assert.Equal(SignalDeliveryStatus.Delivered, result.Status);

        using (var scope = fixture.CreateScope()) {
            var processes = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcess>>();
            var persisted = await processes.FirstOrDefaultAsync(
                q => q.Where(p => p.CanonicalName == process.CanonicalName));
            Assert.Equal("Completed", persisted?.State);
        }
    }

    [Fact]
    public async Task ReportNoDeliveries_WhenNoLiveCatchMatches() {
        fixture.CatchKinds.Add(FlowCatchKind.Signal);

        using var scope  = fixture.CreateScope();
        var       runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
        var results = await runner.ThrowSignalAsync("nobody-listens", (string?)null, null, null, CancellationToken.None);

        Assert.Empty(results);
    }


    [Fact]
    public async Task DeliverToEachBoundaryHost_SeesChildrenRoutedByPriorDelivery() {
        fixture.CatchKinds.Add(FlowCatchKind.Signal);

        var definition = $"{nameof(DualBoundarySignalProcess)}-{Guid.NewGuid():n}";
        using (var scope = fixture.CreateScope()) {
            var registry = scope.ServiceProvider.GetRequiredService<IProcessRegistry>();
            await registry.RegisterAsync(new() {
                Name           = definition,
                Engine         = FlowConstants.Engines.Bpmn,
                DefinitionType = typeof(DualBoundarySignalProcess),
            });
        }

        SchemataProcess process;
        using (var scope = fixture.CreateScope()) {
            var runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
            process = await runner.StartAsync(definition, null, CancellationToken.None);
        }

        IReadOnlyList<SignalDeliveryResult> results;
        using (var scope = fixture.CreateScope()) {
            var runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
            results = await runner.ThrowSignalAsync(
                DualBoundarySignalProcess.SignalName, (string?)null, null, null, CancellationToken.None);
        }

        var result = Assert.Single(results);
        Assert.Equal(SignalDeliveryStatus.Delivered, result.Status);

        using (var scope = fixture.CreateScope()) {
            var tokens = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcessToken>>();
            var routed = new List<SchemataProcessToken>();
            await foreach (var token in tokens.ListAsync<SchemataProcessToken>(
                               q => q.Where(t => t.Process == process.CanonicalName && t.StateName == "after-a"))) {
                routed.Add(token);
            }

            var child = Assert.Single(routed);
            Assert.Equal("Active", child.State);

            var processes = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcess>>();
            var persisted = await processes.FirstOrDefaultAsync(
                q => q.Where(p => p.CanonicalName == process.CanonicalName));
            Assert.NotEqual("Completed", persisted?.State);
        }
    }

    [Fact]
    public async Task RunDeliveriesSerially_WhenConcurrencyIsOne() {
        fixture.CatchKinds.Add(FlowCatchKind.Signal);
        var concurrency = fixture.FlowOptions.SignalBroadcastConcurrency;
        fixture.FlowOptions.SignalBroadcastConcurrency = 1;
        fixture.TransitionDelay = Delay;
        fixture.ResetCounters();

        try {
            await StartWaitingProcessesAsync(3);

            var started = Stopwatch.GetTimestamp();
            var results = await BroadcastAsync();
            var elapsed = Stopwatch.GetElapsedTime(started);

            Assert.All(results, result => Assert.Equal(SignalDeliveryStatus.Delivered, result.Status));

            // A peak of one only measures the bound if the deliveries could have raced: the counter
            // must have seen every target, and the wall clock must show the delays ran end to end
            // rather than side by side.
            Assert.True(fixture.TransitionCount >= 3, $"armed {fixture.TransitionCount} transitions");
            Assert.True(elapsed >= 3 * Delay, $"broadcast took {elapsed.TotalMilliseconds:F0}ms");
            Assert.Equal(1, fixture.PeakConcurrency);
        } finally {
            fixture.TransitionDelay = TimeSpan.Zero;
            fixture.FlowOptions.SignalBroadcastConcurrency = concurrency;
        }
    }

    private async Task<IReadOnlyList<SchemataProcess>> StartWaitingProcessesAsync(int count) {
        var definition = $"{nameof(SignalBroadcastProcess)}-{Guid.NewGuid():n}";

        using (var scope = fixture.CreateScope()) {
            var registry = scope.ServiceProvider.GetRequiredService<IProcessRegistry>();
            await registry.RegisterAsync(new() {
                Name           = definition,
                Engine         = FlowConstants.Engines.Bpmn,
                DefinitionType = typeof(SignalBroadcastProcess),
            });
        }

        var started = new List<SchemataProcess>(count);
        for (var i = 0; i < count; i++) {
            using var scope  = fixture.CreateScope();
            var       runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
            started.Add(await runner.StartAsync(definition, null, CancellationToken.None));
        }

        return started;
    }

    [Fact]
    public async Task Broadcast_Finds_Canonical_References_After_A_Full_Batch_Of_Missing_Processes() {
        fixture.CatchKinds.Add(FlowCatchKind.Signal);
        using (var scope = fixture.CreateScope()) {
            var tokens = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcessToken>>();
            await tokens.AddRangeAsync(Enumerable.Range(0, 257).Select(index => new SchemataProcessToken {
                Name = $"missing-{index}",
                Process = $"processes/missing-{index}",
                ScopeName = "",
                StateName = "signal-catch",
                WaitingAtName = "signal-catch",
                State = "Waiting",
            }));
            await tokens.CommitAsync();
        }

        var processes = await StartWaitingProcessesAsync(2);
        var results = await BroadcastAsync();

        Assert.Equal(processes.Select(process => process.CanonicalName).Order(StringComparer.Ordinal),
                     results.Select(result => result.ProcessCanonicalName));
        Assert.All(results, result => Assert.Equal(SignalDeliveryStatus.Delivered, result.Status));
    }

    [Fact]
    public async Task Broadcast_Captures_Context_Once_And_Delivers_In_Restored_Scopes_Without_Public_Dispatch() {
        var outbound = new Mock<IRequestDispatcher>(MockBehavior.Strict);
        var captures = 0;
        var restores = 0;
        var readScopes = new ConcurrentBag<(IServiceProvider Provider, string? Marker)>();
        var deliveryScopes = new ConcurrentBag<(IServiceProvider Provider, string? Marker, string Process)>();
        var readAdvisor = new Mock<IRepositoryBuildQueryAdvisor<SchemataProcessToken>>();
        readAdvisor.SetupGet(a => a.Order).Returns(0);
        readAdvisor.Setup(a => a.AdviseAsync(
                       It.IsAny<AdviceContext>(), It.IsAny<QueryContainer<SchemataProcessToken>>(), It.IsAny<CancellationToken>()))
                   .Callback((AdviceContext ctx, QueryContainer<SchemataProcessToken> _, CancellationToken _) => {
                       var marker = ctx.ServiceProvider.GetRequiredService<ScopedMarker>().Value;
                       if (marker is not null) {
                           readScopes.Add((ctx.ServiceProvider, marker));
                       }
                   })
                   .ReturnsAsync(AdviseResult.Continue);

        var deliveryAdvisor = new Mock<IRequestPipelineAdvisor<ResourceMethodRequest<SchemataProcess, DeliverSignalRequest, SignalDeliveryResult>, SignalDeliveryResult>>();
        deliveryAdvisor.SetupGet(a => a.Order).Returns(0);
        deliveryAdvisor.Setup(a => a.AdviseAsync(
                           It.IsAny<AdviceContext>(),
                           It.IsAny<ResourceMethodRequest<SchemataProcess, DeliverSignalRequest, SignalDeliveryResult>>(),
                           It.IsAny<RequestHandlerContinuation<SignalDeliveryResult>>(),
                           It.IsAny<CancellationToken>()))
                       .Returns((AdviceContext ctx,
                                 ResourceMethodRequest<SchemataProcess, DeliverSignalRequest, SignalDeliveryResult> req,
                                 RequestHandlerContinuation<SignalDeliveryResult> next,
                                 CancellationToken ct) => {
                           deliveryScopes.Add((ctx.ServiceProvider, ctx.ServiceProvider.GetRequiredService<ScopedMarker>().Value, req.Request.ProcessCanonicalName));
                           return next(ct);
                       });

        var isolated = new EfCoreFlowFixture {
            ConfigureServices = services => {
                services.AddScoped<ScopedMarker>();
                services.AddSingleton<IMessageContextPropagator>(new MarkerPropagator(
                    () => Interlocked.Increment(ref captures),
                    () => Interlocked.Increment(ref restores)));
                services.AddSingleton(readAdvisor.Object);
                services.AddSingleton(deliveryAdvisor.Object);
                services.AddSingleton(outbound.Object);
            },
        };
        await isolated.InitializeAsync();
        try {
            isolated.CatchKinds.Add(FlowCatchKind.Signal);
            var definition = $"{nameof(SignalBroadcastProcess)}-{Guid.NewGuid():n}";
            using (var scope = isolated.CreateScope()) {
                var registry = scope.ServiceProvider.GetRequiredService<IProcessRegistry>();
                await registry.RegisterAsync(new() {
                    Name = definition,
                    Engine = FlowConstants.Engines.Bpmn,
                    DefinitionType = typeof(SignalBroadcastProcess),
                });
            }

            var started = new List<SchemataProcess>();
            for (var i = 0; i < 2; i++) {
                using var scope = isolated.CreateScope();
                var executor = scope.ServiceProvider.GetRequiredService<IRequestExecutor>();
                var process = await executor.StartAsync<ResourceMethodRequest<SchemataProcess, StartProcessRequest, SchemataProcess>, SchemataProcess>(
                    new(FlowOperations.Start, null, new(definition, null, null, null, null, null), null),
                    scope.ServiceProvider, CancellationToken.None);
                started.Add(process);
            }

            IReadOnlyList<SignalDeliveryResult> results;
            IServiceProvider initiatingProvider;
            using (var scope = isolated.CreateScope()) {
                initiatingProvider = scope.ServiceProvider;
                scope.ServiceProvider.GetRequiredService<ScopedMarker>().Value = "broadcast-tenant";
                var executor = scope.ServiceProvider.GetRequiredService<IRequestExecutor>();
                results = await executor.StartAsync<ThrowSignalRequest, IReadOnlyList<SignalDeliveryResult>>(
                    new(SignalName, null, null, null), scope.ServiceProvider, CancellationToken.None);
            }

            Assert.Equal(2, results.Count);
            Assert.All(results, result => Assert.Equal(SignalDeliveryStatus.Delivered, result.Status));
            Assert.Equal(1, captures);
            Assert.Equal(3, restores);
            Assert.NotEmpty(readScopes);
            Assert.All(readScopes, entry => {
                Assert.Equal("broadcast-tenant", entry.Marker);
                Assert.NotSame(initiatingProvider, entry.Provider);
            });
            Assert.Equal(2, deliveryScopes.Count);
            Assert.All(deliveryScopes, entry => {
                Assert.Equal("broadcast-tenant", entry.Marker);
                Assert.NotSame(initiatingProvider, entry.Provider);
            });
            Assert.Equal(2, deliveryScopes.Select(entry => entry.Provider).Distinct(ReferenceEqualityComparer.Instance).Count());
            outbound.VerifyNoOtherCalls();
        } finally {
            await isolated.DisposeAsync();
        }
    }

    private sealed class ScopedMarker
    {
        public string? Value { get; set; }
    }

    private sealed class MarkerPropagator(Action onCapture, Action onRestore) : IMessageContextPropagator
    {
        private const string Key = "test.signal.marker";

        public void Capture(IDictionary<string, string?> items, IServiceProvider source) {
            onCapture();
            if (source.GetService<ScopedMarker>()?.Value is { } value) {
                items[Key] = value;
            }
        }

        public ValueTask RestoreAsync(IReadOnlyDictionary<string, string?> items, IServiceProvider target, CancellationToken ct) {
            onRestore();
            if (items.TryGetValue(Key, out var value) && target.GetService<ScopedMarker>() is { } marker) {
                marker.Value = value;
            }
            return ValueTask.CompletedTask;
        }
    }

    private async Task<IReadOnlyList<SignalDeliveryResult>> BroadcastAsync() {
        using var scope  = fixture.CreateScope();
        var       runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
        return await runner.ThrowSignalAsync(SignalName, (string?)null, null, null, CancellationToken.None);
    }

    private async Task<string?> ReadWaitingAtAsync(string processName) {
        using var scope      = fixture.CreateScope();
        var       repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcessToken>>();
        var token = await repository.FirstOrDefaultAsync(q => q.Where(t => t.Process == processName));
        Assert.NotNull(token);
        return token.WaitingAtName;
    }
}