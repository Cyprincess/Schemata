using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Actor.Foundation.Runtime;
using Schemata.Actor.Skeleton;
using Schemata.Dispatch;
using Xunit;

namespace Schemata.Actor.Foundation.Integration.Tests;

public class RequestDispatchingActorShould
{
    [Fact]
    public async Task Ask_WithDerivedPayload_UsesDeclaredBaseHandlerAndRouteKey() {
        var ledger = new Ledger();
        var (system, registry, root) = Create(services => {
            services.AddKeyedScoped<IRequestHandler<Credit, int>>("selected", (_, _) => new CreditHandler(ledger, 1));
            services.AddKeyedScoped<IRequestHandler<Credit, int>>("other", (_, _) => new CreditHandler(ledger, 100));
            services.AddKeyedScoped<IRequestHandler<BonusCredit, int>>("selected", (_, _) => new BonusHandler(ledger));
        });
        registry.Register("ledger", new(typeof(RequestDispatchingActor), ["selected"]));
        try {
            var actor = await system.GetAsync(new("ledger", "base"));
            var response = await actor.AskAsync<Credit, int>(root, new BonusCredit(7, 90), timeout: TimeSpan.FromSeconds(30));

            Assert.Equal(7, response);
            Assert.Equal(7, ledger.Balance);
        } finally {
            await root.DisposeAsync();
        }
    }

    [Fact]
    public async Task Ask_WithMultipleResponseContracts_SelectsEachDeclaredHandler() {
        var ledger = new Ledger();
        var (system, registry, root) = Create(services => {
            services.AddKeyedScoped<IRequestHandler<Adjustment, int>>("selected", (_, _) => new AdjustmentHandler(ledger));
            services.AddKeyedScoped<IRequestHandler<Adjustment, string>>("selected", (_, _) => new AdjustmentHandler(ledger));
        });
        registry.Register("ledger", new(typeof(RequestDispatchingActor), ["selected"]));
        try {
            var actor = await system.GetAsync(new("ledger", "multiple"));
            var numeric = await actor.AskAsync<Adjustment, int>(root, new(4), timeout: TimeSpan.FromSeconds(30));
            var receipt = await actor.AskAsync<Adjustment, string>(root, new(3), timeout: TimeSpan.FromSeconds(30));

            Assert.Equal(4, numeric);
            Assert.Equal("balance=7", receipt);
            Assert.Equal(7, ledger.Balance);
        } finally {
            await root.DisposeAsync();
        }
    }

    [Fact]
    public async Task Tell_WithExplicitRequestInterface_DispatchesAmbiguousPayloadThroughThatContract() {
        var ledger = new Ledger();
        var (system, registry, root) = Create(services => {
            services.AddKeyedScoped<IRequestHandler<IRequest<int>, int>>("selected", (_, _) => new InterfaceAdjustmentHandler(ledger));
            services.AddKeyedScoped<IRequestHandler<ReadBalance, int>>("selected", (_, _) => new ReadBalanceHandler(ledger));
        });
        registry.Register("ledger", new(typeof(RequestDispatchingActor), ["selected"]));
        try {
            var actor = await system.GetAsync(new("ledger", "tell"));
            await actor.TellAsync<IRequest<int>>(root, new Adjustment(6));
            var balance = await actor.AskAsync<ReadBalance, int>(root, new(), timeout: TimeSpan.FromSeconds(30));

            Assert.Equal(6, balance);
            Assert.Equal(6, ledger.Balance);
        } finally {
            await root.DisposeAsync();
        }
    }

    [Fact]
    public async Task Ask_Delivers_The_Payload_To_The_Addressed_Actor() {
        var expectedActorId = new ActorId("ledger", "chosen");
        var otherActorId = new ActorId("ledger", "other");
        var (system, registry, root) = Create(services => services
            .AddKeyedScoped<IRequestHandler<ReceiptRequest, RoutedReceipt>, ReceiptHandler>("selected"));
        registry.Register("ledger", new(typeof(RequestDispatchingActor), ["selected"]));
        try {
            await system.GetAsync(otherActorId);
            var actor = await system.GetAsync(expectedActorId);
            const string requestPayload = "credit:5";
            var reply = await actor.AskAsync<ReceiptRequest, RoutedReceipt>(
                root, new(requestPayload, otherActorId, expectedActorId), timeout: TimeSpan.FromSeconds(30));

            Assert.Equal(expectedActorId, reply.ActorId);
            Assert.Equal(requestPayload, reply.Payload);
        } finally {
            await root.DisposeAsync();
        }
    }

    [Fact]
    public async Task Tell_WithAmbiguousDeclaredRequest_DoesNotInvokeEitherResponseHandler() {
        var ledger = new Ledger();
        var (system, registry, root) = Create(services => {
            services.AddKeyedScoped<IRequestHandler<Adjustment, int>>("selected", (_, _) => new AdjustmentHandler(ledger));
            services.AddKeyedScoped<IRequestHandler<Adjustment, string>>("selected", (_, _) => new AdjustmentHandler(ledger));
            services.AddKeyedScoped<IRequestHandler<ReadBalance, int>>("selected", (_, _) => new ReadBalanceHandler(ledger));
        });
        registry.Register("ledger", new(typeof(RequestDispatchingActor), ["selected"]));
        try {
            var actor = await system.GetAsync(new("ledger", "ambiguous"));
            await actor.TellAsync(root, new Adjustment(8));
            var balance = await actor.AskAsync<ReadBalance, int>(root, new(), timeout: TimeSpan.FromSeconds(30));

            Assert.Equal(0, balance);
            Assert.Equal(0, ledger.Balance);
        } finally {
            await root.DisposeAsync();
        }
    }

    [Fact]
    public async Task Ask_AfterInferredDispatch_ReusesOnlyMatchingMetadata() {
        var ledger = new Ledger();
        var (system, registry, root) = Create(services => {
            services.AddKeyedScoped<IRequestHandler<Credit, int>>("selected", (_, _) => new CreditHandler(ledger, 1));
        });
        registry.Register("ledger", new(typeof(RequestDispatchingActor), ["selected"]));
        try {
            var actor = await system.GetAsync(new("ledger", "inferred"));
            await actor.TellAsync(root, new Credit(4));
            var balance = await actor.AskAsync<Credit, int>(root, new(3), timeout: TimeSpan.FromSeconds(30));

            Assert.Equal(7, balance);
            Assert.Equal(7, ledger.Balance);
        } finally {
            await root.DisposeAsync();
        }
    }

    [Fact]
    public async Task Ask_Repeated_Contracts_Resolve_And_Dispose_One_Fresh_Scope_Per_Turn() {
        var lifetime = new TurnLifetime();
        var (system, registry, root) = Create(services => {
            services.AddScoped(_ => new TurnDependency(lifetime));
            services.AddKeyedScoped<IRequestHandler<ScopedCredit, CreditReceipt>>("selected",
                (services, _) => new ScopedHandler(services.GetRequiredService<TurnDependency>()));
            services.AddKeyedScoped<IRequestHandler<ScopedLabel, LabelReceipt>>("selected",
                (services, _) => new ScopedHandler(services.GetRequiredService<TurnDependency>()));
        });
        registry.Register("ledger", new(typeof(RequestDispatchingActor), ["selected"]));
        var timeout = TimeSpan.FromSeconds(30);
        try {
            var actor = await system.GetAsync(new("ledger", "scoped"));
            Assert.Equal(new CreditReceipt(7, 1, 0), await actor.AskAsync<ScopedCredit, CreditReceipt>(root, new(7), timeout: timeout));
            Assert.Equal(new LabelReceipt("second", 2, 1), await actor.AskAsync<ScopedLabel, LabelReceipt>(root, new("second"), timeout: timeout));
            Assert.Equal(new CreditReceipt(19, 3, 2), await actor.AskAsync<ScopedCredit, CreditReceipt>(root, new(19), timeout: timeout));
            Assert.Equal(new LabelReceipt("fourth", 4, 3), await actor.AskAsync<ScopedLabel, LabelReceipt>(root, new("fourth"), timeout: timeout));

            await lifetime.FourthDisposal.Task.WaitAsync(timeout);
            Assert.Equal(4, lifetime.Created);
            Assert.Equal(4, lifetime.Disposed);
            Assert.Equal(4, lifetime.Invocations);
        } finally {
            await root.DisposeAsync();
        }
    }

    private static (IActorSystem System, IActorRegistry Registry, ServiceProvider Root) Create(
        Action<IServiceCollection> configure
    ) {
        var services = new ServiceCollection();
        configure(services);
        var root = services.AddSchemataActor().BuildServiceProvider();

        return (root.GetRequiredService<IActorSystem>(), root.GetRequiredService<IActorRegistry>(), root);
    }

    private sealed record ReceiptRequest(string Payload, ActorId First, ActorId Second) : IRequest<RoutedReceipt>;
    private sealed record RoutedReceipt(ActorId ActorId, string Payload);

    private sealed class ReceiptHandler(IActorSystem system) : IRequestHandler<ReceiptRequest, RoutedReceipt>
    {
        public async Task<RoutedReceipt> HandleAsync(ReceiptRequest request, AdviceContext context, CancellationToken ct = default) {
            foreach (var candidate in new[] { request.First, request.Second }) {
                var actor = await system.GetAsync(candidate);
                if (actor is IActorTurnTarget target && await target.IsCurrentAsync(context.ServiceProvider)) {
                    return new(actor.Id, request.Payload);
                }
            }
            throw new InvalidOperationException("Neither actor owns the request turn.");
        }
    }

    private sealed record ScopedCredit(int Amount) : IRequest<CreditReceipt>;
    private sealed record CreditReceipt(int Amount, int Scope, int PreviouslyDisposed);
    private sealed record ScopedLabel(string Text) : IRequest<LabelReceipt>;
    private sealed record LabelReceipt(string Text, int Scope, int PreviouslyDisposed);

    private sealed class TurnLifetime
    {
        public int Created;
        public int Disposed;
        public int Invocations;
        public TaskCompletionSource FourthDisposal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class TurnDependency(TurnLifetime lifetime) : IDisposable
    {
        public int Id { get; } = ++lifetime.Created;
        public int PreviouslyDisposed => lifetime.Disposed;
        public bool IsDisposed { get; private set; }

        public void Invoke() => lifetime.Invocations++;

        public void Dispose() {
            IsDisposed = true;
            if (++lifetime.Disposed == 4) lifetime.FourthDisposal.SetResult();
        }
    }

    private sealed class ScopedHandler(TurnDependency dependency) :
        IRequestHandler<ScopedCredit, CreditReceipt>, IRequestHandler<ScopedLabel, LabelReceipt>
    {
        public Task<CreditReceipt> HandleAsync(ScopedCredit request, AdviceContext context, CancellationToken ct = default) {
            ObserveTurn(context);
            return Task.FromResult(new CreditReceipt(request.Amount, dependency.Id, dependency.PreviouslyDisposed));
        }

        public Task<LabelReceipt> HandleAsync(ScopedLabel request, AdviceContext context, CancellationToken ct = default) {
            ObserveTurn(context);
            return Task.FromResult(new LabelReceipt(request.Text, dependency.Id, dependency.PreviouslyDisposed));
        }

        private void ObserveTurn(AdviceContext context) {
            Assert.Same(dependency, context.ServiceProvider.GetRequiredService<TurnDependency>());
            Assert.False(dependency.IsDisposed);
            dependency.Invoke();
        }
    }

    private sealed class Ledger
    {
        public int Balance { get; set; }
    }

    private record Credit(int Amount) : IRequest<int>;
    private sealed record BonusCredit(int Amount, int Bonus) : Credit(Amount);
    private sealed record Adjustment(int Amount) : IRequest<int>, IRequest<string>;
    private sealed record ReadBalance : IRequest<int>;

    private sealed class CreditHandler(Ledger ledger, int multiplier) : IRequestHandler<Credit, int>
    {
        public Task<int> HandleAsync(Credit request, AdviceContext context, CancellationToken ct = default) {
            ledger.Balance += request.Amount * multiplier;
            return Task.FromResult(ledger.Balance);
        }
    }

    private sealed class BonusHandler(Ledger ledger) : IRequestHandler<BonusCredit, int>
    {
        public Task<int> HandleAsync(BonusCredit request, AdviceContext context, CancellationToken ct = default) {
            ledger.Balance += request.Amount + request.Bonus;
            return Task.FromResult(ledger.Balance);
        }
    }

    private sealed class AdjustmentHandler(Ledger ledger) : IRequestHandler<Adjustment, int>, IRequestHandler<Adjustment, string>
    {
        Task<int> IRequestHandler<Adjustment, int>.HandleAsync(Adjustment request, AdviceContext context, CancellationToken ct) {
            ledger.Balance += request.Amount;
            return Task.FromResult(ledger.Balance);
        }

        Task<string> IRequestHandler<Adjustment, string>.HandleAsync(Adjustment request, AdviceContext context, CancellationToken ct) {
            ledger.Balance += request.Amount;
            return Task.FromResult($"balance={ledger.Balance}");
        }
    }

    private sealed class InterfaceAdjustmentHandler(Ledger ledger) : IRequestHandler<IRequest<int>, int>
    {
        public Task<int> HandleAsync(IRequest<int> request, AdviceContext context, CancellationToken ct = default) {
            ledger.Balance += ((Adjustment)request).Amount;
            return Task.FromResult(ledger.Balance);
        }
    }

    private sealed class ReadBalanceHandler(Ledger ledger) : IRequestHandler<ReadBalance, int>
    {
        public Task<int> HandleAsync(ReadBalance request, AdviceContext context, CancellationToken ct = default) => Task.FromResult(ledger.Balance);
    }
}
