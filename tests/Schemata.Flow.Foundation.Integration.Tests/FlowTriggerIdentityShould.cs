using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;
using Schemata.Dispatch;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Flow.Bpmn;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Tests.Shared;
using Schemata.Resource.Skeleton.Commands;
using Xunit;

namespace Schemata.Flow.Foundation.Integration.Tests;

public sealed class FlowTriggerIdentityShould
{
    [Fact]
    public async Task Subscription_Delivers_Only_Its_Inline_Catch_While_Ambiguous_Correlation_Does_Not_Move() {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var root = CreateHost(connection);
        using var scope = root.CreateScope();
        var provider = scope.ServiceProvider;
        await provider.GetRequiredService<FlowDb>().Database.EnsureCreatedAsync();
        await provider.GetRequiredService<IProcessRegistry>().RegisterAsync<InlineCatches>(EngineKey);
        var runner = provider.GetRequiredService<IFlowRunner<SchemataProcess, SchemataProcessToken>>();
        var process = await runner.StartAsync(nameof(InlineCatches));
        var processName = Assert.IsType<string>(process.CanonicalName);
        var initial = await CurrentTokenAsync();
        var initialTransitions = await TransitionsAsync();

        await Assert.ThrowsAsync<FailedPreconditionException>(() =>
            runner.CorrelateAsync(process, "reply", (string?)null, initial.CanonicalName, null, CancellationToken.None).AsTask());
        Assert.Equal("wait", (await CurrentTokenAsync()).WaitingAtName);
        Assert.Equal(initialTransitions, await TransitionsAsync());

        var delivery = provider.GetRequiredService<IRequestHandler<DeliverMatchedCatchRequest, SignalDeliveryResult>>();
        var advice = new AdviceContext(provider);
        var stale = await delivery.HandleAsync(new(processName, "reply", new object(), initial.CanonicalName,
            new HashSet<string> { "obsolete" }), advice);
        Assert.Equal(SignalDeliveryStatus.NoLongerWaiting, stale.Status);
        Assert.Equal(initialTransitions, await TransitionsAsync());

        var delivered = await delivery.HandleAsync(new(processName, "reply", new object(), initial.CanonicalName,
            new HashSet<string> { "second" }), advice);
        Assert.Equal(SignalDeliveryStatus.Delivered, delivered.Status);
        var moved = await CurrentTokenAsync();
        Assert.Equal(initial.CanonicalName, moved.CanonicalName);
        Assert.Equal("second-result", moved.StateName);
        Assert.Null(moved.WaitingAtName);
        Assert.Equal(initialTransitions.Length + 1, (await TransitionsAsync()).Length);

        async Task<SchemataProcessToken> CurrentTokenAsync() {
            using var read = root.CreateScope();
            var tokens = read.ServiceProvider.GetRequiredService<IRepository<SchemataProcessToken>>();
            return Assert.Single(await tokens.ListAsync(row => row.Where(t => t.Process == processName)).ToListAsync());
        }

        async Task<Guid[]> TransitionsAsync() {
            using var read = root.CreateScope();
            var transitions = read.ServiceProvider.GetRequiredService<IRepository<SchemataProcessTransition>>();
            return (await transitions.ListAsync(row => row.Where(t => t.Process == processName)).ToListAsync())
                .Select(t => t.Uid).Order().ToArray();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Signal_Forks_Two_Selected_Catches_In_One_Turn(bool addressed) {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var root = CreateHost(connection);
        using var scope = root.CreateScope();
        var provider = scope.ServiceProvider;
        await provider.GetRequiredService<FlowDb>().Database.EnsureCreatedAsync();
        await provider.GetRequiredService<IProcessRegistry>().RegisterAsync<InlineSignalCatches>(EngineKey);
        var runner = provider.GetRequiredService<IFlowRunner<SchemataProcess, SchemataProcessToken>>();
        var process = await runner.StartAsync(nameof(InlineSignalCatches));

        if (addressed) {
            var name = Assert.IsType<string>(process.CanonicalName);
            var token = Assert.Single(await provider.GetRequiredService<IRepository<SchemataProcessToken>>()
                .ListAsync(row => row.Where(t => t.Process == name)).ToListAsync());
            await provider.GetRequiredService<FlowRunner<SchemataProcess, SchemataProcessToken>>()
                .RunEventAsync(name, token.CanonicalName, new Signal { Name = "reply" }, null, CancellationToken.None);
        } else {
            var result = Assert.Single(await runner.ThrowSignalAsync("reply", (string?)null, null, null, CancellationToken.None));
            Assert.Equal(SignalDeliveryStatus.Delivered, result.Status);
        }
        using var read = root.CreateScope();
        var tokens = await read.ServiceProvider.GetRequiredService<IRepository<SchemataProcessToken>>()
            .ListAsync(row => row.Where(t => t.Process == process.CanonicalName)).ToListAsync();
        Assert.Equal(["first-result", "second-result"], tokens.Where(token => token.State == "Active").Select(t => t.StateName).Order());
        var transitions = await read.ServiceProvider.GetRequiredService<IRepository<SchemataProcessTransition>>()
            .ListAsync(row => row.Where(t => t.Process == process.CanonicalName)).ToListAsync();
        Assert.Single(transitions, transition => transition.Kind == TransitionKind.Fork);
    }

    [Fact]
    public async Task Broadcast_Inline_Event_Subprocess_Signal_Spawns_A_Child_Without_Leaving_The_Original_Wait() {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var root = CreateHost(connection);
        using var scope = root.CreateScope();
        var provider = scope.ServiceProvider;
        await provider.GetRequiredService<FlowDb>().Database.EnsureCreatedAsync();
        await provider.GetRequiredService<IProcessRegistry>().RegisterAsync<InlineSignalSubProcess>(EngineKey);
        var runner = provider.GetRequiredService<IFlowRunner<SchemataProcess, SchemataProcessToken>>();
        var process = await runner.StartAsync(nameof(InlineSignalSubProcess));

        var result = Assert.Single(await runner.ThrowSignalAsync("alert", (string?)null, null, null, CancellationToken.None));

        Assert.Equal(SignalDeliveryStatus.Delivered, result.Status);
        using var read = root.CreateScope();
        var tokens = await read.ServiceProvider.GetRequiredService<IRepository<SchemataProcessToken>>()
            .ListAsync(row => row.Where(t => t.Process == process.CanonicalName)).ToListAsync();
        Assert.Collection(tokens.OrderBy(t => t.StateName),
            child => Assert.Equal(("alert-task", "Active", (string?)null), (child.StateName, child.State, child.WaitingAtName)),
            parent => Assert.Equal(("wait", "Waiting", "wait"), (parent.StateName, parent.State, parent.WaitingAtName)));
        var transitions = await read.ServiceProvider.GetRequiredService<IRepository<SchemataProcessTransition>>()
            .ListAsync(row => row.Where(t => t.Process == process.CanonicalName)).ToListAsync();
        var spawn = Assert.Single(transitions, transition => transition.Kind == TransitionKind.Spawn);
        Assert.Equal(("alert", "alert-task"), (spawn.Event, spawn.Posterior));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Interrupting_Signal_Skips_Canceled_Cohorts_And_Does_Not_Target_New_Hosts(bool matched) {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var root = CreateHost(connection);
        using var scope = root.CreateScope();
        var provider = scope.ServiceProvider;
        await provider.GetRequiredService<FlowDb>().Database.EnsureCreatedAsync();
        await provider.GetRequiredService<IProcessRegistry>().RegisterAsync<InterruptingSignalSubProcess>(EngineKey);
        var runner = provider.GetRequiredService<IFlowRunner<SchemataProcess, SchemataProcessToken>>();
        var process = await runner.StartAsync(nameof(InterruptingSignalSubProcess));
        var name = Assert.IsType<string>(process.CanonicalName);

        var initial = await ReadTokensAsync();
        var hosts = initial.Where(token => token.State == "Active").ToArray();
        Assert.Equal(new[] { "left", "middle", "right" }, hosts.Select(token => token.StateName).Order());

        var result = matched
            ? await provider.GetRequiredService<IRequestHandler<DeliverMatchedCatchRequest, SignalDeliveryResult>>()
                .HandleAsync(new(name, "interrupt", new object(), null, new HashSet<string> { "interrupt-start", "replacement-boundary" }), new(provider))
            : Assert.Single(await runner.ThrowSignalAsync("interrupt", (string?)null, null, null, CancellationToken.None));

        Assert.Equal(SignalDeliveryStatus.Delivered, result.Status);
        var tokens = await ReadTokensAsync();
        var replacement = Assert.Single(tokens, token => token.State == "Active");
        Assert.Equal("replacement", replacement.StateName);
        Assert.Equal(hosts.Select(token => token.Uid).Order(),
            tokens.Where(token => token.State == "Cancelled").Select(token => token.Uid).Order());

        using var read = root.CreateScope();
        var moves = await read.ServiceProvider.GetRequiredService<IRepository<SchemataProcessTransition>>()
            .ListAsync(query => query.Where(row => row.Process == name && row.Event == "interrupt")).ToListAsync();
        var spawn = Assert.Single(moves, row => row.Kind == TransitionKind.Spawn);
        Assert.Equal((replacement.CanonicalName, "replacement"), (spawn.Token, spawn.Posterior));
        Assert.Equal(3, moves.Count(row => row.Kind == TransitionKind.Cancel));
        Assert.DoesNotContain(moves, row => row.Posterior == "replacement-boundary" || row.Previous == "replacement-boundary");

        async Task<List<SchemataProcessToken>> ReadTokensAsync() {
            using var readScope = root.CreateScope();
            return await readScope.ServiceProvider.GetRequiredService<IRepository<SchemataProcessToken>>()
                .ListAsync(query => query.Where(row => row.Process == name)).ToListAsync();
        }
    }

    [Fact]
    public async Task History_Records_The_Fired_Escalation_When_A_Differently_Named_Boundary_Catches_It() {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var root = CreateHost(connection);
        using var scope = root.CreateScope();
        var provider = scope.ServiceProvider;
        await provider.GetRequiredService<FlowDb>().Database.EnsureCreatedAsync();
        await provider.GetRequiredService<IProcessRegistry>().RegisterAsync<EscalationBoundary>(EngineKey);
        var runner = provider.GetRequiredService<FlowRunner<SchemataProcess, SchemataProcessToken>>();
        var process = await runner.StartAsync(nameof(EscalationBoundary));
        var name = Assert.IsType<string>(process.CanonicalName);
        var host = Assert.Single(await provider.GetRequiredService<IRepository<SchemataProcessToken>>()
            .ListAsync(row => row.Where(t => t.Process == name)).ToListAsync());

        await runner.RunEventAsync(name, host.CanonicalName,
            new EscalationDefinition { Name = "Urgent", EscalationCode = "urgent" }, null, CancellationToken.None);

        using var read = root.CreateScope();
        var history = await read.ServiceProvider.GetRequiredService<IRepository<SchemataProcessTransition>>()
            .ListAsync(row => row.Where(t => t.Process == name)).ToListAsync();
        var cancel = Assert.Single(history, row => row.Kind == TransitionKind.Cancel && row.Token == host.CanonicalName);
        var route = Assert.Single(history, row => row.Previous == "escalation-boundary" && row.Posterior == "handling");
        Assert.Equal("Urgent", cancel.Event);
        Assert.Equal("Urgent", route.Event);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Decode_Inline_Message_Using_The_Waiting_Process_Version(bool remote) {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var root = CreateHost(connection);
        using var scope = root.CreateScope();
        var provider = scope.ServiceProvider;
        await provider.GetRequiredService<FlowDb>().Database.EnsureCreatedAsync();
        var registry = provider.GetRequiredService<IProcessRegistry>();
        var runner = provider.GetRequiredService<IFlowRunner<SchemataProcess, SchemataProcessToken>>();
        const string definition = "versioned-reply";
        await registry.RegisterAsync<VersionedMessage<QuantityReply>>(EngineKey, c => c.Name = definition);
        var old = await runner.StartAsync(definition);
        await registry.RegisterAsync<VersionedMessage<ReferenceReply>>(EngineKey, c => {
            c.Name = definition;
            c.Version = "2";
            c.IsLatest = true;
        });
        var latest = await runner.StartAsync(definition, new StartProcessOptions { DefinitionVersion = "latest" });
        var initial = Assert.Single(await TokensAsync(old));
        Assert.Equal("wait", initial.WaitingAtName);

        if (remote) {
            await Assert.ThrowsAsync<InvalidArgumentException>(() => RunRemoteAsync(old, new ReferenceReply("wrong type", true)));
            await AssertStillWaitingAsync();
            await Assert.ThrowsAsync<FlowTriggerConditionNotMetException>(() => RunRemoteAsync(old, new QuantityReply(0)));
            await AssertStillWaitingAsync();
            await RunRemoteAsync(old, new QuantityReply(7));
            await RunRemoteAsync(latest, new ReferenceReply("R9", true));
        } else {
            await Assert.ThrowsAsync<InvalidArgumentException>(() => runner.CorrelateAsync(old, "reply",
                """{"quantity":"wrong type"}""", null, null, CancellationToken.None).AsTask());
            await AssertStillWaitingAsync();
            await Assert.ThrowsAsync<FlowTriggerConditionNotMetException>(() => runner.CorrelateAsync(old, "reply",
                """{"quantity":0}""", null, null, CancellationToken.None).AsTask());
            await AssertStillWaitingAsync();
            await runner.CorrelateAsync(old, "reply", """{"qUaNtItY":7}""", null, null, CancellationToken.None);
            await runner.CorrelateAsync(latest, "reply", """{"reference":"R9","accept":true}""", null, null, CancellationToken.None);
        }

        var oldToken = Assert.Single(await TokensAsync(old));
        Assert.Equal(("recorded", "7", initial.Uid), (oldToken.StateName, oldToken.Annotations["reply"], oldToken.Uid));
        var latestToken = Assert.Single(await TokensAsync(latest));
        Assert.Equal(("recorded", "R9"), (latestToken.StateName, latestToken.Annotations["reply"]));
        using var read = root.CreateScope();
        var history = read.ServiceProvider.GetRequiredService<IRepository<SchemataProcessTransition>>();
        foreach (var process in new[] { old, latest }) {
            var moves = await history.ListAsync(query => query.Where(t => t.Process == process.CanonicalName && t.Event == "reply")).ToListAsync();
            Assert.Equal("recorded", Assert.Single(moves).Posterior);
        }

        async Task AssertStillWaitingAsync() {
            var token = Assert.Single(await TokensAsync(old));
            Assert.Equal((initial.Uid, initial.Timestamp, "wait"), (token.Uid, token.Timestamp, token.WaitingAtName));
            Assert.Empty(provider.GetRequiredService<List<string>>());
            using var check = root.CreateScope();
            var turns = await check.ServiceProvider.GetRequiredService<IRepository<SchemataProcessTransition>>()
                .ListAsync(query => query.Where(t => t.Process == old.CanonicalName)).ToListAsync();
            Assert.Equal("Start", Assert.Single(turns).Event);
        }

        async Task<List<SchemataProcessToken>> TokensAsync(SchemataProcess process) {
            using var read = root.CreateScope();
            return await read.ServiceProvider.GetRequiredService<IRepository<SchemataProcessToken>>()
                .ListAsync(query => query.Where(t => t.Process == process.CanonicalName)).ToListAsync();
        }

        async Task RunRemoteAsync(SchemataProcess process, object payload) {
            var name = Assert.IsType<string>(process.CanonicalName);
            var codec = provider.GetRequiredService<IRequestCodec<ResourceMethodRequest<SchemataProcess, RunEventRequest, ProcessSnapshot>, ProcessSnapshot>>();
            var message = new Message { Name = "reply", PayloadType = typeof(object) };
            var request = new ResourceMethodRequest<SchemataProcess, RunEventRequest, ProcessSnapshot>(
                FlowConstants.Operations.RunEvent, name, new(name, null, message, payload), null);
            var decoded = codec.DecodeRequest(codec.EncodeRequest(request), null);
            await provider.GetRequiredService<IRequestExecutor>().StartAsync<ResourceMethodRequest<SchemataProcess, RunEventRequest, ProcessSnapshot>, ProcessSnapshot>(
                decoded, provider, CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Bind_Each_Inline_Signal_Branch_Before_Any_Procedure_Runs(bool matched, bool separateTokens) {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var root = CreateHost(connection);
        using var scope = root.CreateScope();
        var provider = scope.ServiceProvider;
        await provider.GetRequiredService<FlowDb>().Database.EnsureCreatedAsync();
        var definition = separateTokens ? typeof(TypedSignalOnParallelTokens) : typeof(TypedSignalFanOut);
        await provider.GetRequiredService<IProcessRegistry>().RegisterAsync(new() {
            Name = definition.Name, DefinitionType = definition, Engine = EngineKey,
        });
        var runner = provider.GetRequiredService<IFlowRunner<SchemataProcess, SchemataProcessToken>>();
        var process = await runner.StartAsync(definition.Name);
        var name = Assert.IsType<string>(process.CanonicalName);
        var initial = await ReadAsync();
        if (separateTokens) {
            Assert.Equal(new[] { "quantity", "reference" }, initial.Tokens.Select(t => t.WaitingAtName).OfType<string>().Order());
        } else {
            var token = Assert.Single(initial.Tokens);
            Assert.Equal(("wait", "wait"), (token.StateName, token.WaitingAtName));
        }

        if (!separateTokens) {
            var refused = await DeliverAsync("""{"quantity":3,"reference":"R9","accept":false}""");
            Assert.Equal(SignalDeliveryStatus.ConditionNotMet, refused.Status);
            Assert.Null(refused.Error);
            await AssertUnchangedAsync();
        }

        foreach (var payload in new[] {
                     """{"quantity":3,"reference":9,"accept":true}""",
                     """{"quantity":"invalid","reference":"R9","accept":true}""",
                 }) {
            var invalid = await DeliverAsync(payload);
            Assert.Equal(SignalDeliveryStatus.Failed, invalid.Status);
            Assert.IsType<InvalidArgumentException>(invalid.Error);
            await AssertUnchangedAsync();
        }

        var accepted = await DeliverAsync("""{"quantity":3,"reference":"R9","accept":true}""");
        Assert.Equal(SignalDeliveryStatus.Delivered, accepted.Status);
        var final = await ReadAsync();
        Assert.Equal(new[] { "record-quantity", "record-reference" }.Order(), provider.GetRequiredService<List<string>>().Order());
        Assert.Equal(("quantity-result", "3"), Branch("quantity-result"));
        Assert.Equal(("reference-result", "R9"), Branch("reference-result"));
        var moves = final.History.Where(t => t.Event == "reply").ToList();
        Assert.Equal(new[] { "quantity-result", "reference-result" }, moves.Where(t => t.Kind == TransitionKind.Move).Select(t => t.Posterior).Order());
        if (separateTokens) {
            Assert.All(moves, t => Assert.Equal(TransitionKind.Move, t.Kind));
        } else {
            Assert.Single(moves, t => t.Kind == TransitionKind.Fork);
        }

        (string? State, string? Payload) Branch(string state) {
            var token = Assert.Single(final.Tokens, t => t.StateName == state);
            return (token.StateName, token.Annotations["reply"]);
        }

        async Task<SignalDeliveryResult> DeliverAsync(string payload) {
            if (!matched) {
                return Assert.Single(await runner.ThrowSignalAsync("reply", payload, null, null, CancellationToken.None));
            }

            return await provider.GetRequiredService<IRequestHandler<DeliverMatchedCatchRequest, SignalDeliveryResult>>()
                .HandleAsync(new(name, "reply", payload, null, new HashSet<string> { "quantity", "reference" }), new(provider));
        }

        async Task AssertUnchangedAsync() {
            var current = await ReadAsync();
            Assert.Equal(initial.Tokens.Select(t => (t.Uid, t.Timestamp, t.StateName, t.WaitingAtName)).OrderBy(t => t.Uid),
                current.Tokens.Select(t => (t.Uid, t.Timestamp, t.StateName, t.WaitingAtName)).OrderBy(t => t.Uid));
            Assert.All(current.Tokens, token => Assert.Empty(token.Annotations));
            Assert.Empty(provider.GetRequiredService<List<string>>());
            Assert.Equal(initial.History.Select(t => t.Uid).Order(), current.History.Select(t => t.Uid).Order());
        }

        async Task<(List<SchemataProcessToken> Tokens, List<SchemataProcessTransition> History)> ReadAsync() {
            using var read = root.CreateScope();
            var tokens = await read.ServiceProvider.GetRequiredService<IRepository<SchemataProcessToken>>()
                .ListAsync(q => q.Where(t => t.Process == name)).ToListAsync();
            var history = await read.ServiceProvider.GetRequiredService<IRepository<SchemataProcessTransition>>()
                .ListAsync(q => q.Where(t => t.Process == name)).ToListAsync();
            return (tokens, history);
        }
    }

    private const string EngineKey = "custom-routing";

    private static ServiceProvider CreateHost(SqliteConnection connection) {
        var services = new ServiceCollection();
        services.AddDbContextFactory<FlowDb>(options => options.UseSqlite(connection)
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataProcess, EfCoreRepository<FlowDb, SchemataProcess>>();
        services.AddRepository<SchemataProcessToken, EfCoreRepository<FlowDb, SchemataProcessToken>>();
        services.AddRepository<SchemataProcessTransition, EfCoreRepository<FlowDb, SchemataProcessTransition>>();
        services.AddRepository<SchemataProcessSource, EfCoreRepository<FlowDb, SchemataProcessSource>>();
        services.AddRepository<SchemataProcessCompensation, EfCoreRepository<FlowDb, SchemataProcessCompensation>>();
        services.AddScoped<IUnitOfWork<FlowDb>, EfCoreUnitOfWork<FlowDb>>();
        var resources = new ResourceRegistry();
        resources.Add(new(typeof(SchemataProcess)), []);
        resources.Add(new(typeof(SchemataProcessToken)), []);
        services.AddSingleton(resources).AddSingleton<IResourceTypeResolver, DefaultResourceTypeResolver>();
        FlowTestCreation.Register(services);
        services.AddLogging();
        services.AddSchemataJsonSerializer(options => options.PropertyNameCaseInsensitive = true);
        services.AddSingleton<List<string>>();
        services.AddSchemataFlow();
        var catches = new Mock<IFlowCatchHandler>();
        catches.Setup(handler => handler.Handles(It.IsIn(FlowCatchKind.Message, FlowCatchKind.Signal))).Returns(true);
        catches.Setup(handler => handler.ArmAsync(It.IsAny<FlowTransitionContext>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.CompletedTask);
        services.AddSingleton(catches.Object);
        var engine = new BpmnEngine<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>();
        services.AddKeyedSingleton<IFlowRuntime<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>>(EngineKey, engine);
        services.AddKeyedSingleton<IFlowRuntime>(EngineKey, engine);
        return services.BuildServiceProvider();
    }

    public class InlineCatches : ProcessDefinition
    {
        public InlineCatches() : this(false, new Message { Name = "reply" }) { }

        protected InlineCatches(bool parallel, IEventDefinition declared) {
            var start = new StartEvent { Name = "start" };
            var wait = new EventBasedGateway { Name = "wait", Parallel = parallel };
            var first = new FlowEvent { Name = "first", Position = EventPosition.IntermediateCatch, Definition = declared };
            var second = new FlowEvent { Name = "second", Position = EventPosition.IntermediateCatch, Definition = declared };
            var firstResult = new UserTask { Name = "first-result" };
            var secondResult = new UserTask { Name = "second-result" };
            Elements.AddRange([start, wait, first, second, firstResult, secondResult]);
            Flows.AddRange([
                new() { Source = start, Target = wait },
                new() { Source = wait, Target = first }, new() { Source = wait, Target = second },
                new() { Source = first, Target = firstResult }, new() { Source = second, Target = secondResult },
            ]);
        }
    }

    public sealed class InlineSignalCatches() : InlineCatches(true, new Signal { Name = "reply" });

    public sealed record QuantityReply(int Quantity);

    public sealed record ReferenceReply(string Reference, bool Accept);

    public sealed class VersionedMessage<TReply> : ProcessDefinition
    {
        public VersionedMessage() {
            var start = new StartEvent { Name = "start" };
            var wait = new FlowEvent {
                Name = "wait", Position = EventPosition.IntermediateCatch,
                Definition = new Message { Name = "reply", PayloadType = typeof(TReply) },
            };
            var done = Record<TReply>("done", reply => reply switch {
                QuantityReply quantity => quantity.Quantity.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ReferenceReply reference => reference.Reference,
                _ => throw new InvalidOperationException(),
            });
            var end = new EndEvent { Name = "end" };
            var visible = new UserTask { Name = "recorded" };
            Elements.AddRange([start, wait, done, visible, end]);
            Flows.AddRange([
                new() { Source = start, Target = wait },
                new() { Source = wait, Target = done, Condition = new LambdaConditionExpression {
                    Lambda = condition => new(condition.Payload is QuantityReply { Quantity: > 0 } or ReferenceReply { Accept: true }),
                } },
                new() { Source = done, Target = visible }, new() { Source = visible, Target = end },
            ]);
        }
    }

    public sealed class TypedSignalOnParallelTokens() : TypedSignalFanOut(true);

    public class TypedSignalFanOut : ProcessDefinition
    {
        public TypedSignalFanOut() : this(false) { }

        protected TypedSignalFanOut(bool separateTokens) {
            var start = new StartEvent { Name = "start" };
            FlowElement wait = separateTokens
                ? new ParallelGateway { Name = "fork" }
                : new EventBasedGateway { Name = "wait", Parallel = true };
            var quantity = new FlowEvent {
                Name = "quantity", Position = EventPosition.IntermediateCatch, Definition = new Signal<QuantityReply> { Name = "reply" },
            };
            var reference = new FlowEvent {
                Name = "reference", Position = EventPosition.IntermediateCatch, Definition = new Signal<ReferenceReply> { Name = "reply" },
            };
            var left = Record<QuantityReply>("record-quantity", reply => reply.Quantity.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var right = Record<ReferenceReply>("record-reference", reply => reply.Reference);
            var decision = new ExclusiveGateway { Name = "allow-reference" };
            var leftResult = new UserTask { Name = "quantity-result" };
            var rightResult = new UserTask { Name = "reference-result" };
            Elements.AddRange([start, wait, quantity, reference, left, right, decision, leftResult, rightResult]);
            Flows.AddRange([
                new() { Source = start, Target = wait },
                new() { Source = wait, Target = quantity }, new() { Source = wait, Target = reference },
                new() { Source = quantity, Target = left }, new() { Source = left, Target = leftResult },
                new() { Source = reference, Target = decision },
                new() { Source = decision, Target = right, Condition = new LambdaConditionExpression {
                    Lambda = ctx => new(Assert.IsType<ReferenceReply>(ctx.Payload).Accept),
                } },
                new() { Source = right, Target = rightResult },
            ]);
        }
    }

    private static ProcedureTask<T> Record<T>(string name, Func<T, string> display) => new() {
        Name = name,
        Body = (ctx, payload, _) => {
            ctx.Token.Annotations["reply"] = display(payload);
            ctx.GetRequiredService<List<string>>().Add(name);
            return ValueTask.CompletedTask;
        },
    };

    public sealed class InlineSignalSubProcess : InlineCatches
    {
        public InlineSignalSubProcess() {
            var start = new StartEvent {
                Name = "alert-start", Interrupting = false, Definition = new Signal { Name = "alert" },
            };
            var task = new UserTask { Name = "alert-task" };
            var end = new EndEvent { Name = "alert-end" };
            Elements.Add(new EventSubProcess {
                Name = "alert-subprocess",
                Children = { start, task, end },
                ChildFlows = { new() { Source = start, Target = task }, new() { Source = task, Target = end } },
            });
        }
    }

    public sealed class InterruptingSignalSubProcess : ProcessDefinition
    {
        public InterruptingSignalSubProcess() {
            var signal = new Signal { Name = "interrupt" };
            var start = new StartEvent { Name = "start" };
            var split = new ParallelGateway { Name = "split" };
            var end = new EndEvent { Name = "end" };
            var interrupt = new StartEvent { Name = "interrupt-start", Interrupting = true, Definition = signal };
            var replacement = new UserTask { Name = "replacement" };
            var boundary = new FlowEvent {
                Name = "replacement-boundary", Position = EventPosition.Boundary, Definition = signal,
                AttachedTo = replacement, Interrupting = true,
            };
            var done = new EndEvent { Name = "done" };
            var subProcess = new EventSubProcess {
                Name = "on-interrupt", Children = { interrupt, replacement, boundary, done },
                ChildFlows = {
                    new() { Source = interrupt, Target = replacement },
                    new() { Source = replacement, Target = done },
                    new() { Source = boundary, Target = done },
                },
            };
            Elements.AddRange([start, split, end, subProcess]);
            Flows.Add(new() { Source = start, Target = split });
            foreach (var name in new[] { "left", "middle", "right" }) {
                var host = new UserTask { Name = name };
                Elements.Add(host);
                Flows.Add(new() { Source = split, Target = host });
                Flows.Add(new() { Source = host, Target = end });
            }
        }
    }

    public sealed class EscalationBoundary : ProcessDefinition
    {
        public EscalationBoundary() {
            var start = new StartEvent { Name = "start" };
            var host = new UserTask { Name = "host" };
            var boundary = new FlowEvent {
                Name = "escalation-boundary", Position = EventPosition.Boundary, AttachedTo = host, Interrupting = true,
                Definition = new EscalationDefinition { Name = "AnyEscalation" },
            };
            var handling = new UserTask { Name = "handling" };
            var end = new EndEvent { Name = "end" };
            Elements.AddRange([start, host, boundary, handling, end]);
            Flows.AddRange([
                new() { Source = start, Target = host }, new() { Source = host, Target = end },
                new() { Source = boundary, Target = handling }, new() { Source = handling, Target = end },
            ]);
        }
    }

    public sealed class FlowDb(DbContextOptions<FlowDb> options) : DbContext(options)
    {
        public DbSet<SchemataProcess> Processes => Set<SchemataProcess>();
        public DbSet<SchemataProcessToken> Tokens => Set<SchemataProcessToken>();
        public DbSet<SchemataProcessTransition> Transitions => Set<SchemataProcessTransition>();
        public DbSet<SchemataProcessSource> Sources => Set<SchemataProcessSource>();
        public DbSet<SchemataProcessCompensation> Compensations => Set<SchemataProcessCompensation>();

        protected override void OnModelCreating(ModelBuilder builder) {
            builder.Entity<SchemataProcess>().Ignore(process => process.DisplayNames);
            builder.Entity<SchemataProcess>().Ignore(process => process.Descriptions);
        }
    }
}
