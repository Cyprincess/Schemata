using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Common;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Flow.Foundation;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Foundation.Integration.Tests.Fixtures;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Builders;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Flow.StateMachine;
using Schemata.Flow.StateMachine.Extensions;
using Schemata.Resource.Skeleton.Commands;
using Xunit;
using FlowModel = Schemata.Flow.Skeleton.Models;

namespace Schemata.Flow.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
public class SignalBroadcastShould : IAsyncLifetime
{
    private readonly EfCoreFlowFixture fixture = new();

    public Task InitializeAsync() => fixture.InitializeAsync();

    public Task DisposeAsync() => fixture.DisposeAsync();

    private const string SignalName = "broadcast-signal";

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
            var tokens = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcessToken>>();
            var token = Assert.Single(await tokens.ListAsync(q => q.Where(t => t.Process == process.CanonicalName)).ToListAsync());
            Assert.Equal("signaled", token.StateName);
            var transitions = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcessTransition>>();
            var moves = await transitions.ListAsync(q => q.Where(t => t.Process == process.CanonicalName)).ToListAsync();
            var boundary = Assert.Single(moves, t => t.Event == BoundarySignalProcess.SignalName);
            Assert.Equal("host", boundary.Previous);
            Assert.Equal("signaled", boundary.Posterior);
        }
    }

    [Fact]
    public async Task Report_A_Guard_Refusal_Without_Failing_The_Wait_Or_The_Other_Recipient() {
        fixture.CatchKinds.Add(FlowCatchKind.Signal);
        fixture.FlowOptions.SignalBroadcastConcurrency = 1;

        string accepted;
        string declined;
        using (var setup = fixture.CreateScope()) {
            var registry = setup.ServiceProvider.GetRequiredService<IProcessRegistry>();
            await registry.RegisterAsync<GuardedBroadcastProcess>(FlowConstants.Engines.StateMachine);
            var runner = setup.ServiceProvider.GetRequiredService<FlowRunner>();
            accepted = Assert.IsType<string>((await runner.StartAsync(nameof(GuardedBroadcastProcess), null, CancellationToken.None)).CanonicalName);
            declined = Assert.IsType<string>((await runner.StartAsync(nameof(GuardedBroadcastProcess), null, CancellationToken.None)).CanonicalName);
        }

        IReadOnlyList<SignalDeliveryResult> results;
        using (var caller = fixture.CreateScope()) {
            results = await caller.ServiceProvider.GetRequiredService<FlowRunner>().ThrowSignalAsync(
                SignalName, new BroadcastSelection(accepted), null, null, CancellationToken.None);
        }

        Assert.Equal(2, results.Count);
        var refused = Assert.Single(results, result => result.ProcessCanonicalName == declined);
        Assert.Equal(SignalDeliveryStatus.ConditionNotMet, refused.Status);
        Assert.Null(refused.Error);
        Assert.Equal(SignalDeliveryStatus.Delivered,
            Assert.Single(results, result => result.ProcessCanonicalName == accepted).Status);

        using var reader = fixture.CreateScope();
        var processes = reader.ServiceProvider.GetRequiredService<IRepository<SchemataProcess>>();
        var declinedRow = await processes.SingleOrDefaultAsync(q => q.Where(row => row.CanonicalName == declined));
        var acceptedRow = await processes.SingleOrDefaultAsync(q => q.Where(row => row.CanonicalName == accepted));
        Assert.Equal("Waiting", declinedRow?.State);
        Assert.Equal("Completed", acceptedRow?.State);
        Assert.Equal("wait", await ReadWaitingAtAsync(declined));
        Assert.Null(await ReadWaitingAtAsync(accepted));
        var transitions = reader.ServiceProvider.GetRequiredService<IRepository<SchemataProcessTransition>>();
        Assert.Equal("wait", Assert.Single(await transitions.ListAsync(q => q.Where(row => row.Process == declined)).ToListAsync()).Posterior);
        var delivered = Assert.Single(await transitions.ListAsync(q => q.Where(row => row.Process == accepted)).ToListAsync(), row => row.Event == SignalName);
        Assert.Equal("end", delivered.Posterior);
        Assert.Empty(reader.ServiceProvider.GetRequiredService<StampCaptureObserver>().Failed);
    }

    public sealed record BroadcastSelection(string Recipient);

    public sealed class GuardedBroadcastProcess : FlowModel.ProcessDefinition
    {
        public GuardedBroadcastProcess() {
            var start = new FlowModel.StartEvent { Name = "start" };
            var gateway = new FlowModel.EventBasedGateway { Name = "wait" };
            var signal = new FlowModel.Signal<BroadcastSelection> { Name = SignalName };
            var caught = new FlowModel.FlowEvent { Name = "catch", Position = FlowModel.EventPosition.IntermediateCatch, Definition = signal };
            var end = new FlowModel.EndEvent { Name = "end" };
            Elements.AddRange([start, gateway, caught, end]);
            Signals.Add(signal);
            Flows.AddRange([
                new() { Source = start, Target = gateway },
                new() { Source = gateway, Target = caught },
                new() { Source = caught, Target = end, Condition = new LambdaConditionExpression {
                    Lambda = context => new(Assert.IsType<BroadcastSelection>(context.Payload).Recipient == context.Process?.CanonicalName),
                } },
            ]);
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

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Limit_Outstanding_Signal_Deliveries_Until_Their_Pipelines_Complete(int concurrency) {
        var active = 0;
        var observed = new ConcurrentQueue<int>();
        using var entered = new SemaphoreSlim(0);
        using var handled = new SemaphoreSlim(0);
        using var execute = new SemaphoreSlim(0);
        using var finish = new SemaphoreSlim(0);
        var advisor = new Mock<IRequestPipelineAdvisor<ResourceMethodRequest<SchemataProcess, DeliverSignalRequest, SignalDeliveryResult>, SignalDeliveryResult>>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(),
                   It.IsAny<ResourceMethodRequest<SchemataProcess, DeliverSignalRequest, SignalDeliveryResult>>(),
                   It.IsAny<RequestHandlerContinuation<SignalDeliveryResult>>(), It.IsAny<CancellationToken>()))
               .Returns(async (AdviceContext _, ResourceMethodRequest<SchemataProcess, DeliverSignalRequest, SignalDeliveryResult> _,
                   RequestHandlerContinuation<SignalDeliveryResult> next, CancellationToken ct) => {
                   var entering = Interlocked.Increment(ref active);
                   observed.Enqueue(entering);
                   entered.Release();
                   try {
                       await execute.WaitAsync(ct);
                       var result = await next(ct);
                       handled.Release();
                       await finish.WaitAsync(ct);
                       return result;
                   } finally {
                       Interlocked.Decrement(ref active);
                   }
               });
        var host = new EfCoreFlowFixture { ConfigureServices = services => services.AddSingleton(advisor.Object) };
        host.FlowOptions.SignalBroadcastConcurrency = concurrency;
        host.CatchKinds.Add(FlowCatchKind.Signal);
        await host.InitializeAsync();
        try {
            var processes = await StartWaitingProcessesAsync(4, host);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var scope = host.CreateScope();
            var runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
            var broadcasting = runner.ThrowSignalAsync(SignalName, (string?)null, null, null, deadline.Token).AsTask();
            IReadOnlyList<SignalDeliveryResult> results;
            var released = 0;
            try {
                for (var i = 0; i < concurrency; i++) await entered.WaitAsync(deadline.Token);
                while (released < processes.Count) {
                    execute.Release();
                    await handled.WaitAsync(deadline.Token);
                    finish.Release();
                    released++;
                    if (released + concurrency <= processes.Count) await entered.WaitAsync(deadline.Token);
                }
            } finally {
                if (released != processes.Count) deadline.Cancel();
                results = await broadcasting;
            }
            Assert.Equal(processes.Select(p => p.CanonicalName).Order(), results.Select(result => result.ProcessCanonicalName).Order());
            Assert.All(results, result => Assert.Equal(SignalDeliveryStatus.Delivered, result.Status));
            Assert.Equal(processes.Count, observed.Count);
            Assert.Equal(concurrency, observed.Max());
        } finally {
            await host.DisposeAsync();
        }
    }

    private async Task<IReadOnlyList<SchemataProcess>> StartWaitingProcessesAsync(int count, EfCoreFlowFixture? host = null) {
        host ??= fixture;
        var definition = $"{nameof(SignalBroadcastProcess)}-{Guid.NewGuid():n}";

        using (var scope = host.CreateScope()) {
            var registry = scope.ServiceProvider.GetRequiredService<IProcessRegistry>();
            await registry.RegisterAsync(new() {
                Name           = definition,
                Engine         = FlowConstants.Engines.Bpmn,
                DefinitionType = typeof(SignalBroadcastProcess),
            });
        }

        var started = new List<SchemataProcess>(count);
        for (var i = 0; i < count; i++) {
            using var scope  = host.CreateScope();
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
                    new(FlowConstants.Operations.Start, null, new(definition, null, null, null, null, null), null),
                    scope.ServiceProvider, CancellationToken.None);
                started.Add(process);
            }

            IReadOnlyList<SignalDeliveryResult> results;
            IServiceProvider initiatingProvider;
            using (var scope = isolated.CreateScope()) {
                initiatingProvider = scope.ServiceProvider;
                scope.ServiceProvider.GetRequiredService<ScopedMarker>().Value = "broadcast-tenant";
                var executor = scope.ServiceProvider.GetRequiredService<IRequestExecutor>();
                results = await executor.StartAsync<Schemata.Flow.Foundation.Commands.ThrowSignalRequest, IReadOnlyList<SignalDeliveryResult>>(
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FlowRunner_Preserves_Payloads_And_Uses_One_Root_Rpc_Per_Broadcast(
        bool rabbitMqBeforeFlow
    ) {
        using var broker   = new BrokerPair(serviceName: $"flow-r6-{rabbitMqBeforeFlow}", autoForward: true);
        var workerDbCs     = $"Data Source=flow-r6-worker-{Guid.NewGuid():n};Mode=Memory;Cache=Shared";
        var clientDbCs     = $"Data Source=flow-r6-client-{Guid.NewGuid():n};Mode=Memory;Cache=Shared";
        await using var workerKeep = new SqliteConnection(workerDbCs);
        await using var clientKeep = new SqliteConnection(clientDbCs);
        await workerKeep.OpenAsync();
        await clientKeep.OpenAsync();

        var observed = new ConcurrentQueue<(string Process, string Kind, object? Value)>();
        void ConfigureContainer(IServiceCollection services, bool isWorker) {
            services.AddLogging();
            services.Configure<JsonSerializerOptions>(o => {
                o.PropertyNameCaseInsensitive = true;
                SchemataJson.ConfigureDefaults(o);
            });
            if (rabbitMqBeforeFlow) {
                if (isWorker) {
                    broker.ConfigureWorker(services);
                } else {
                    broker.ConfigureClient(services);
                }
            }

            var cs = isWorker ? workerDbCs : clientDbCs;
            services.AddDbContextFactory<FlowR6DbContext>(o => o.UseSqlite(cs).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            services.AddRepository<SchemataProcess, EfCoreRepository<FlowR6DbContext, SchemataProcess>>();
            services.AddRepository<SchemataProcessToken, EfCoreRepository<FlowR6DbContext, SchemataProcessToken>>();
            services.AddRepository<SchemataProcessTransition, EfCoreRepository<FlowR6DbContext, SchemataProcessTransition>>();
            services.AddRepository<SchemataProcessSource, EfCoreRepository<FlowR6DbContext, SchemataProcessSource>>();
            services.AddRepository<SchemataProcessCompensation, EfCoreRepository<FlowR6DbContext, SchemataProcessCompensation>>();
            services.AddRepository<SchemataProcessParticipant, EfCoreRepository<FlowR6DbContext, SchemataProcessParticipant>>();
            services.AddScoped<IUnitOfWork<FlowR6DbContext>, EfCoreUnitOfWork<FlowR6DbContext>>();
            FlowFixtureServices.AddResourceTypeResolver(services, typeof(SchemataProcess), typeof(SchemataProcessToken));
            Schemata.Tests.Shared.FlowTestCreation.Register(services);

            services.AddSchemataFlow();
            services.TryAddKeyedSingleton<
                IFlowRuntime<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>,
                StateMachineEngine<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>>(FlowConstants.Engines.StateMachine);
            services.TryAddKeyedSingleton<IFlowRuntime>(FlowConstants.Engines.StateMachine,
                (sp, _) => sp.GetRequiredKeyedService<IFlowRuntime<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>>(FlowConstants.Engines.StateMachine));
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IFlowEngineValidator, StateMachineFlowEngineValidator>());

            if (isWorker) {
                services.AddSingleton(observed);
                var catches = new Mock<IFlowCatchHandler>();
                catches.Setup(handler => handler.Handles(It.IsAny<FlowCatchKind>()))
                       .Returns((FlowCatchKind kind) => kind is FlowCatchKind.Message or FlowCatchKind.Signal);
                catches.Setup(handler => handler.ArmAsync(It.IsAny<FlowTransitionContext>(), It.IsAny<CancellationToken>()))
                       .Returns(ValueTask.CompletedTask);
                services.AddSingleton(catches.Object);
            } else {
                // Disable client business writes on Flow entities.
                services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataProcess>, ForbidClientProcessWrite>());
            }

            if (!rabbitMqBeforeFlow) {
                if (isWorker) {
                    broker.ConfigureWorker(services);
                } else {
                    broker.ConfigureClient(services);
                }
            }
        }

        var clientServices = new ServiceCollection();
        ConfigureContainer(clientServices, isWorker: false);
        var workerServices = new ServiceCollection();
        ConfigureContainer(workerServices, isWorker: true);

        await using var clientRoot = clientServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var workerRoot = workerServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        await using (var init = workerRoot.CreateAsyncScope()) {
            await init.ServiceProvider.GetRequiredService<FlowR6DbContext>().Database.EnsureCreatedAsync();
        }

        const string catchDef = "r6-catch-def";
        const string otherDef = "r6-other-def";

        foreach (var root in new[] { clientRoot, workerRoot }) {
            var registry = root.GetRequiredService<IProcessRegistry>();
            await registry.RegisterAsync<R6PayloadProcess>(configure: c => c.Name = catchDef);
            await registry.RegisterAsync<R6UnrelatedSignalProcess>(configure: c => c.Name = otherDef);
        }

        await broker.RunWorkerAsync(workerRoot, BrokerPair.Timeout, CancellationToken.None, async ct => {
            async Task<(SchemataProcess Process, string Token)> StartWaitingAsync(string def) {
                await using var scope = clientRoot.CreateAsyncScope();
                var runner  = scope.ServiceProvider.GetRequiredService<FlowRunner>();
                var process = await runner.StartAsync(def, null, ct);
                var snap    = await runner.CompleteAsync(process, null, null, ct);
                return (process, snap.Tokens.Single().CanonicalName!);
            }

            // 1. Message catch: non-null registered object, nonempty JSON via string overload, literal string via (object) overload.
            var (mObj, _) = await StartWaitingAsync(catchDef);
            await using (var s = clientRoot.CreateAsyncScope()) {
                await s.ServiceProvider.GetRequiredService<FlowRunner>()
                       .CorrelateAsync(mObj, nameof(R6PayloadProcess.Msg), new R6Count(7), null, null, ct);
            }

            var (mJson, _) = await StartWaitingAsync(catchDef);
            await using (var s = clientRoot.CreateAsyncScope()) {
                await s.ServiceProvider.GetRequiredService<FlowRunner>()
                       .CorrelateAsync(mJson, nameof(R6PayloadProcess.Msg), """{"count":3}""", null, null, ct);
            }

            var (mLit, _) = await StartWaitingAsync(catchDef);
            await using (var s = clientRoot.CreateAsyncScope()) {
                await s.ServiceProvider.GetRequiredService<FlowRunner>()
                       .CorrelateAsync(mLit, nameof(R6PayloadProcess.LiteralMessage), (object)"""{"count":3}""", null, null, ct);
            }

            // 2. Signal catch: non-null registered object, nonempty JSON via string overload, literal string via (object) overload.
            //    Also start an unrelated waiting process so we verify no writes on non-matching targets and 1 root RPC per broadcast!
            var (unrelated, _) = await StartWaitingAsync(otherDef);

            var (sObj1, _) = await StartWaitingAsync(catchDef);
            var (sObj2, _) = await StartWaitingAsync(catchDef);
            var rpcsBeforeBroadcast = broker.Requests.Count;
            IReadOnlyList<SignalDeliveryResult> objBroadcast;
            await using (var s = clientRoot.CreateAsyncScope()) {
                objBroadcast = await s.ServiceProvider.GetRequiredService<FlowRunner>()
                                      .ThrowSignalAsync(nameof(R6PayloadProcess.Sig), new R6Count(11), null, null, ct);
            }
            var requests = broker.Requests;
            Assert.Equal(rpcsBeforeBroadcast + 1, requests.Count);
            var tag = requests[rpcsBeforeBroadcast].DeliveryTag;
            Assert.Equal(tag, await broker.WaitForAckAsync(tag, BrokerPair.Timeout, ct));
            Assert.Equal(2, objBroadcast.Count);
            Assert.All(objBroadcast, r => {
                Assert.Equal(SignalDeliveryStatus.Delivered, r.Status);
                Assert.Equal(catchDef, r.DefinitionName);
                Assert.Equal("1", r.DefinitionVersion);
                Assert.Null(r.Error);
            });

            var (sJson, _) = await StartWaitingAsync(catchDef);
            await using (var s = clientRoot.CreateAsyncScope()) {
                _ = await s.ServiceProvider.GetRequiredService<FlowRunner>()
                           .ThrowSignalAsync(nameof(R6PayloadProcess.Sig), """{"count":3}""", null, null, ct);
            }

            var (sLit, _) = await StartWaitingAsync(catchDef);
            await using (var s = clientRoot.CreateAsyncScope()) {
                _ = await s.ServiceProvider.GetRequiredService<FlowRunner>()
                           .ThrowSignalAsync(nameof(R6PayloadProcess.LiteralSignal), (object)"""{"count":3}""", null, null, ct);
            }

            // Verify non-matching target stayed Waiting with no extra transition written beyond Start + Advance!
            await using (var checkScope = workerRoot.CreateAsyncScope()) {
                var procRepo = checkScope.ServiceProvider.GetRequiredService<IRepository<SchemataProcess>>();
                var untouched = await procRepo.FirstOrDefaultAsync(q => q.Where(p => p.CanonicalName == unrelated.CanonicalName), ct);
                Assert.NotNull(untouched);
                Assert.Equal("Waiting", untouched.State);
                var transitions = await checkScope.ServiceProvider.GetRequiredService<IRepository<SchemataProcessTransition>>()
                                                  .ListAsync<SchemataProcessTransition>(q => q.Where(t => t.Process == unrelated.CanonicalName), ct)
                                                  .ToListAsync(ct);
                Assert.Equal(2, transitions.Count);
                Assert.Equal(["Start", "Advance"], transitions.Select(t => t.Event).ToArray());
            }

            // 3. Explicit RunEventAsync: registered object and plain literal string (same JSON text!).
            var defObj = clientRoot.GetRequiredService<IProcessRegistry>().GetRegistration(catchDef, "1")!.Definition;
            var msgTrigger = defObj.Messages.Single(m => m.Name == nameof(R6PayloadProcess.Msg));

            var (reObj, reObjTok) = await StartWaitingAsync(catchDef);
            await using (var s = clientRoot.CreateAsyncScope()) {
                await s.ServiceProvider.GetRequiredService<FlowRunner>()
                       .RunEventAsync(reObj.CanonicalName!, reObjTok, msgTrigger, new R6Count(9), ct);
            }

            var (reStr, reStrTok) = await StartWaitingAsync(catchDef);
            await using (var s = clientRoot.CreateAsyncScope()) {
                await s.ServiceProvider.GetRequiredService<FlowRunner>()
                       .RunEventAsync(reStr.CanonicalName!, reStrTok,
                           defObj.Messages.Single(m => m.Name == nameof(R6PayloadProcess.LiteralMessage)), """{"count":3}""", ct);
            }

            // Verify all observed action values on the worker.
            var byProcess = observed.ToDictionary(x => x.Process, x => x.Value);
            Assert.Equal(7, Assert.IsType<R6Count>(byProcess[mObj.CanonicalName!]).Count);
            Assert.Equal(3, Assert.IsType<R6Count>(byProcess[mJson.CanonicalName!]).Count);
            Assert.Equal("""{"count":3}""", Assert.IsType<string>(byProcess[mLit.CanonicalName!]));

            Assert.Equal(11, Assert.IsType<R6Count>(byProcess[sObj1.CanonicalName!]).Count);
            Assert.Equal(11, Assert.IsType<R6Count>(byProcess[sObj2.CanonicalName!]).Count);
            Assert.Equal(3, Assert.IsType<R6Count>(byProcess[sJson.CanonicalName!]).Count);
            Assert.Equal("""{"count":3}""", Assert.IsType<string>(byProcess[sLit.CanonicalName!]));

            Assert.Equal(9, Assert.IsType<R6Count>(byProcess[reObj.CanonicalName!]).Count);
            Assert.Equal("""{"count":3}""", Assert.IsType<string>(byProcess[reStr.CanonicalName!]));

        });
    }

    public sealed record R6Count(int Count);

    public sealed class R6PayloadProcess : ProcessDefinition
    {
        public NoneTask Waiting { get; set; } = null!;
        public EndEvent Done    { get; set; } = null!;

        public Message<R6Count> Msg { get; set; } = null!;
        public Signal<R6Count>  Sig { get; set; } = null!;
        public Message<string> LiteralMessage { get; set; } = null!;
        public Signal<string> LiteralSignal { get; set; } = null!;

        public R6PayloadProcess() {
            this.Start().Go(Waiting);
            this.During(Waiting).Await(
                this.On(Msg).OnEnter((ctx, _) => Observe(ctx, "msg")).Go(Done),
                this.On(Sig).OnEnter((ctx, _) => Observe(ctx, "sig")).Go(Done),
                this.On(LiteralMessage).OnEnter((ctx, _) => Observe(ctx, "msg")).Go(Done),
                this.On(LiteralSignal).OnEnter((ctx, _) => Observe(ctx, "sig")).Go(Done));
        }

        private static ValueTask Observe(FlowTaskContext context, string kind) {
            context.GetRequiredService<ConcurrentQueue<(string, string, object?)>>()
                .Enqueue((context.Process.CanonicalName!, kind, context.Payload));
            return ValueTask.CompletedTask;
        }
    }

    public sealed class R6UnrelatedSignalProcess : ProcessDefinition
    {
        public NoneTask Waiting { get; set; } = null!;
        public EndEvent Done    { get; set; } = null!;

        public Signal<R6Count> OtherSig { get; set; } = null!;

        public R6UnrelatedSignalProcess() {
            this.Start().Go(Waiting);
            this.During(Waiting).Await(this.On(OtherSig).Go(Done));
        }
    }

    private sealed class ForbidClientProcessWrite : IRepositoryAddAdvisor<SchemataProcess>
    {
        public int Order => int.MinValue;
        public Task<AdviseResult> AdviseAsync(
            AdviceContext ctx, IRepository<SchemataProcess> repo, SchemataProcess entity, MutationOptions opts, CancellationToken ct
        ) => throw new InvalidOperationException("Client must not write SchemataProcess.");
    }

    private sealed class FlowR6DbContext(DbContextOptions<FlowR6DbContext> options) : DbContext(options)
    {
        public DbSet<SchemataProcess>             Processes     => Set<SchemataProcess>();
        public DbSet<SchemataProcessToken>        Tokens        => Set<SchemataProcessToken>();
        public DbSet<SchemataProcessTransition>   Transitions   => Set<SchemataProcessTransition>();
        public DbSet<SchemataProcessSource>       Sources       => Set<SchemataProcessSource>();
        public DbSet<SchemataProcessCompensation> Compensations => Set<SchemataProcessCompensation>();
        public DbSet<SchemataProcessParticipant>  Participants  => Set<SchemataProcessParticipant>();
    }
}