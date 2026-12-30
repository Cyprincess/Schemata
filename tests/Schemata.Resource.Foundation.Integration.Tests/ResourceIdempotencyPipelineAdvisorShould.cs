using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Actor.Foundation;
using Schemata.Actor.Foundation.Handlers;
using Schemata.Actor.Foundation.Runtime;
using Schemata.Actor.Skeleton;
using Schemata.Caching.Skeleton;
using Schemata.Core.Building;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Resource.Skeleton.Commands;
using Xunit;

namespace Schemata.Resource.Foundation.Integration.Tests;

public class ResourceIdempotencyPipelineAdvisorShould
{
    private const string HandlerKey = "credit-turn";
    private static readonly ActorId Address = new("ledger", "first");
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Cancelled_Actor_Method_Keeps_The_Original_Reservation_While_Synchronous_Business_Work_Completes() {
        var ledger = new Ledger();
        var services = new ServiceCollection();
        services.AddDispatch();
        services.AddSchemataActor();
        services.AddMemoryCacheProvider();
        services.Configure<SchemataResourceOptions>(options => options.IdempotencyPendingWait = TimeSpan.Zero);
        var registry = new ResourceRegistry();
        registry.Add(new ResourceAttribute(typeof(Account)), [new("credit", typeof(CreditHandler), ResourceMethodScope.Collection)]);
        services.AddSingleton(registry);
        services.AddSingleton(ledger);
        services.AddSingleton<IActorRouting<Credit>, Routing>();
        services.AddSingleton<IRequestRoute<Credit, Receipt>>(new ActorRequestRoute<Credit, Receipt>("local-credit"));
        services.AddKeyedScoped<IRequestHandler<Credit, Receipt>, CreditHandler>(HandlerKey);
        services.AddKeyedScoped<IRequestHandler<ReadBalance, int>, BalanceHandler>(HandlerKey);
        services.AddScoped<IRequestHandler<ResourceMethodRequest<Account, Credit, Receipt>, Receipt>,
            ResourceMethodForwardHandler<Account, Credit, Receipt>>();
        services.AddScoped<IRequestPipelineAdvisor<ResourceMethodRequest<Account, Credit, Receipt>, Receipt>,
            ResourceMethodIdempotencyPipelineAdvisor<Account, Credit, Receipt>>();

        await using var root = services.BuildServiceProvider();
        root.GetRequiredService<IActorRegistry>().Register(Address.Type, new(typeof(RequestDispatchingActor), [HandlerKey]));
        await using var scope = root.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        var dispatcher = provider.GetRequiredService<IRequestDispatcher>();
        var cache = provider.GetRequiredService<ICacheProvider>();
        using var cancellation = new CancellationTokenSource();
        var original = CreateCredit();
        var first = SendAsync(original, cancellation.Token);
        ResourceDispatchExecution reservation;
        byte[] pending;
        try {
            await ledger.Entered.Task.WaitAsync(Deadline);
            reservation = Assert.IsType<ResourceDispatchExecution>(original.Dispatch);
            pending = Assert.IsType<byte[]>(await cache.GetAsync(reservation.Key));
            Assert.Equal(reservation.Reservation, pending);

            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Deadline));
            await Assert.ThrowsAsync<AbortedException>(() => SendAsync(CreateCredit()).WaitAsync(Deadline));
            Assert.Equal(pending, await cache.GetAsync(reservation.Key));
            Assert.Equal(HandlerKey, Assert.Single(ledger.HandlerKeys));
            Assert.Empty(ledger.Credits);
        } finally {
            ledger.Release.TrySetResult();
        }

        var actor = await provider.GetRequiredService<IActorSystem>().GetAsync(Address);
        Assert.Equal(7, await actor.AskAsync<ReadBalance, int>(provider, new(), timeout: Deadline));
        Assert.Equal(7, Assert.Single(ledger.Credits));
        Assert.Equal(HandlerKey, Assert.Single(ledger.HandlerKeys));
        Assert.Equal(pending, await cache.GetAsync(reservation.Key));
        await Assert.ThrowsAsync<AbortedException>(() => SendAsync(CreateCredit()).WaitAsync(Deadline));

        Task<Receipt> SendAsync(ResourceMethodRequest<Account, Credit, Receipt> envelope, CancellationToken ct = default) =>
            dispatcher.SendAsync<ResourceMethodRequest<Account, Credit, Receipt>, Receipt>(envelope, ct);
    }

    private static ResourceMethodRequest<Account, Credit, Receipt> CreateCredit() =>
        new("credit", null, new() { RequestId = "credit-1", Amount = 7 }, null);

    [CanonicalName("accounts/{account}")]
    private sealed class Account : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
    }

    private sealed class Credit : ICommand<Receipt>, ICanonicalName, IRequestPrincipal, IRequestIdentification
    {
        public int Amount { get; init; }
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
        public ClaimsPrincipal? Principal { get; set; }
        public string? RequestId { get; set; }
    }

    private sealed class Receipt : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
    }

    private sealed record ReadBalance : IRequest<int>;

    private sealed class Ledger
    {
        public ConcurrentQueue<string> HandlerKeys { get; } = new();
        public ConcurrentQueue<int> Credits { get; } = new();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Routing : IActorRouting<Credit>
    {
        public ValueTask<ActorId?> ResolveAsync(Credit request, IServiceProvider services, CancellationToken ct) => ValueTask.FromResult<ActorId?>(Address);
    }

    private sealed class CreditHandler(Ledger ledger, [ServiceKey] string key) : IRequestHandler<Credit, Receipt>
    {
        public Task<Receipt> HandleAsync(Credit request, AdviceContext context, CancellationToken ct = default) {
            ledger.HandlerKeys.Enqueue(key);
            ledger.Entered.TrySetResult();
            ledger.Release.Task.GetAwaiter().GetResult();
            ledger.Credits.Enqueue(request.Amount);
            return Task.FromResult(new Receipt { CanonicalName = "accounts/first" });
        }
    }

    private sealed class BalanceHandler(Ledger ledger) : IRequestHandler<ReadBalance, int>
    {
        public Task<int> HandleAsync(ReadBalance request, AdviceContext context, CancellationToken ct = default) => Task.FromResult(ledger.Credits.Sum());
    }
}
