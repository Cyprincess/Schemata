using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;
using Schemata.Actor.Foundation.Handlers;
using Schemata.Actor.Foundation.Runtime;
using Schemata.Actor.Skeleton;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Xunit;

namespace Schemata.Actor.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class ActorRequestRouteShould
{
    private const string Key = "selected";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly ActorId Address = new("work", "same");

    [Fact]
    public async Task Outer_Advice_Encloses_Routing_And_The_Completed_Turn() {
        var steps = new List<string>();
        var atReply = Signal();
        var release = Signal();
        await using var host = new Host(routing: (_, _) => {
            steps.Add("route");
            return Address;
        }, advisor: async (_, _, next, ct) => {
            steps.Add("enter advice");
            var result = await next(ct);
            steps.Add("exit advice");
            return result;
        }, turn: async (run, ctx, envelope) => {
            await run.OnReceiveAsync(ctx, envelope);
            steps.Add("reply recorded");
            atReply.SetResult();
            await release.Task;
            steps.Add("turn complete");
        });
        await using var caller = host.Root.CreateAsyncScope();
        var call = caller.ServiceProvider.GetRequiredService<IRequestDispatcher>().SendAsync<Work, ScopeStamp>(new((_, _) => {
            steps.Add("handle");
            return Task.CompletedTask;
        }));
        try {
            await atReply.Task.WaitAsync(Deadline);
            Assert.Equal(["enter advice", "route", "handle", "reply recorded"], steps);
            Assert.False(call.IsCompleted);
        } finally {
            release.TrySetResult();
        }
        await call.WaitAsync(Deadline);
        Assert.Equal(["enter advice", "route", "handle", "reply recorded", "turn complete", "exit advice"], steps);
    }

    [Fact]
    public async Task Short_Circuit_Skips_Routing_And_Enqueue() {
        await using var host = new Host(
            routing: (_, _) => throw new InvalidOperationException("Short-circuited request was routed."),
            advisor: (context, _, _, _) => Task.FromResult(context.ServiceProvider.GetRequiredService<ScopeStamp>()));
        await using var caller = host.Root.CreateAsyncScope();
        var result = await caller.ServiceProvider.GetRequiredService<IRequestDispatcher>()
            .SendAsync<Work, ScopeStamp>(new((_, _) => throw new InvalidOperationException("Handler was entered.")));

        Assert.Same(caller.ServiceProvider.GetRequiredService<ScopeStamp>(), result);
        Assert.Equal(0, host.Turns);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Nested_Advice_Uses_The_Turn_Scope_And_Can_Reject_Before_A_Write(bool reject) {
        var advised = new List<ScopeStamp>();
        var routed = new List<ScopeStamp>();
        ScopeStamp? innerScope = null;
        var writes = 0;
        await using var host = new Host(actorKey: "current-actor", routing: (request, services) => {
            routed.Add(services.GetRequiredService<ScopeStamp>());
            return request.Name is "alias" ? new ActorId("work", "same") : Address;
        }, advisor: (context, request, next, ct) => {
            var stamp = context.ServiceProvider.GetRequiredService<ScopeStamp>();
            advised.Add(stamp);
            return reject && request.Name == "alias" ? Task.FromResult(stamp) : next(ct);
        });
        await using var caller = host.Root.CreateAsyncScope();
        var callerStamp = caller.ServiceProvider.GetRequiredService<ScopeStamp>();
        var result = await caller.ServiceProvider.GetRequiredService<IRequestDispatcher>()
            .SendAsync<Work, ScopeStamp>(new(async (outer, ct) => {
                var executor = outer.ServiceProvider.GetRequiredService<IRequestExecutor>();
                innerScope = await executor.ExecuteAsync<Work, ScopeStamp>(new((_, _) => {
                    writes++;
                    return Task.CompletedTask;
                }, "alias"), outer, ct);
            })).WaitAsync(Deadline);

        Assert.NotSame(callerStamp, result);
        Assert.Same(result, innerScope);
        Assert.Equal([callerStamp, result], advised);
        Assert.Equal(reject ? new[] { callerStamp } : new[] { callerStamp, result }, routed);
        Assert.Equal(1, host.Turns);
        Assert.Equal(reject ? 0 : 1, writes);
    }

    [Fact]
    public async Task Same_Turn_Without_A_Matching_Handler_Does_Not_Fall_Back_Or_Ask() {
        await using var host = new Host(actorKey: "current-actor");
        await using var caller = host.Root.CreateAsyncScope();
        var dispatcher = caller.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        await dispatcher.SendAsync<Work, ScopeStamp>(new(async (context, ct) => {
            var executor = context.ServiceProvider.GetRequiredService<IRequestExecutor>();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                executor.ExecuteAsync<UnboundWork, ScopeStamp>(new(), context, ct));
            Assert.Contains(nameof(UnboundWork), error.Message);
        })).WaitAsync(Deadline);

        Assert.Equal(1, host.Turns);
    }

    [Fact]
    public async Task Different_Address_Runs_In_Its_Own_Turn_With_The_Actor_Key() {
        await using var host = new Host(routing: (request, _) => new ActorId(Address.Type, request.Name), actorKey: "current-actor");
        await using var caller = host.Root.CreateAsyncScope();
        ScopeStamp? nested = null;
        var dispatcher = caller.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var outer = await dispatcher.SendAsync<Work, ScopeStamp>(new(async (context, ct) => {
            nested = await context.ServiceProvider.GetRequiredService<IRequestExecutor>()
                .ExecuteAsync<Work, ScopeStamp>(new(Name: "other"), context, ct);
        })).WaitAsync(Deadline);

        Assert.NotNull(nested);
        Assert.NotSame(outer, nested);
        Assert.Equal(2, host.Turns);
    }

    [Fact]
    public async Task Namesake_In_A_Different_Runtime_Runs_In_Its_Own_Turn() {
        await using var target = new Host();
        await using var origin = new Host(target: target.System);
        var source = origin.Root.GetRequiredService<IActorSystemFactory>().Create(origin.Root);
        await using var ownedSource = (IActorSystemLifetime)source;
        await using var caller = origin.Root.CreateAsyncScope();
        var actor = await source.GetAsync(Address);
        ScopeStamp? nested = null;
        var outer = await actor.AskAsync<Work, ScopeStamp>(caller.ServiceProvider, new(async (context, ct) => {
            var executor = context.ServiceProvider.GetRequiredService<IRequestExecutor>();
            nested = await executor.ExecuteAsync<Work, ScopeStamp>(new(), context, ct);
        }), timeout: Deadline);

        Assert.NotNull(nested);
        Assert.NotSame(outer, nested);
        Assert.Equal(1, origin.Turns);
        Assert.Equal(1, target.Turns);
    }

    [Fact]
    public async Task Graceful_Drain_Allows_Only_The_Already_Bound_Turn_To_Compose() {
        var entered = Signal();
        var release = Signal();
        await using var host = new Host(routing: (request, _) => new ActorId(Address.Type, request.Name));
        await host.Application.StartAsync();
        await using var caller = host.Root.CreateAsyncScope();
        var dispatcher = caller.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var accepted = dispatcher.SendAsync<Work, ScopeStamp>(new(async (context, ct) => {
            entered.SetResult();
            await release.Task;
            var executor = context.ServiceProvider.GetRequiredService<IRequestExecutor>();
            var inner = await executor.ExecuteAsync<Work, ScopeStamp>(new(), context, ct);
            Assert.Same(context.ServiceProvider.GetRequiredService<ScopeStamp>(), inner);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                executor.ExecuteAsync<Work, ScopeStamp>(new(Name: "other"), context, ct));
        }));
        Task shutdown;
        try {
            await entered.Task.WaitAsync(Deadline);
            host.Root.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            shutdown = host.Application.StopAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.SendAsync<Work, ScopeStamp>(new()));
            Assert.False(shutdown.IsCompleted);
        } finally {
            release.TrySetResult();
        }

        await accepted.WaitAsync(Deadline);
        await shutdown.WaitAsync(Deadline);
        Assert.Equal(1, host.Turns);
    }

    [Fact]
    public async Task Explicit_Self_Ask_Still_Rejects_Reentry() {
        await using var host = new Host();
        await using var caller = host.Root.CreateAsyncScope();
        var actor = await host.System.GetAsync(Address);
        await actor.AskAsync<Work, ScopeStamp>(caller.ServiceProvider, new(async (context, ct) => {
            await Assert.ThrowsAsync<InvalidOperationException>(() => actor.AskAsync<Work, ScopeStamp>(
                context.ServiceProvider, new(), timeout: Deadline, ct: ct).AsTask());
        }), timeout: Deadline);

        Assert.Equal(1, host.Turns);
    }

    [Fact]
    public async Task No_Address_Invokes_The_Keyed_Stage_With_The_Original_Context() {
        await using var host = new Host(routing: (_, _) => null, actorKey: "current-actor", usesDefaultRoute: true);
        await using var caller = host.Root.CreateAsyncScope();
        var context = new AdviceContext(caller.ServiceProvider);
        var route = caller.ServiceProvider.GetRequiredService<IRequestRoute<Work, ScopeStamp>>();
        var result = await route.InvokeAsync(new((actual, _) => {
            Assert.Same(context, actual);
            return Task.CompletedTask;
        }), context, null, default);

        Assert.Same(caller.ServiceProvider.GetRequiredService<ScopeStamp>(), result);
        Assert.Equal(0, host.Turns);
    }

    [Fact]
    public async Task Abandonment_Before_Resolution_Prevents_A_Late_Write() {
        var beforeResolution = Signal();
        var release = Signal();
        await using var host = new Host(turn: async (run, context, envelope) => {
            if (beforeResolution.TrySetResult()) await release.Task;
            await run.OnReceiveAsync(context, envelope);
        });
        await using var caller = host.Root.CreateAsyncScope();
        using var cancellation = new CancellationTokenSource();
        var execution = new ResourceDispatchExecution();
        var writes = 0;
        var call = ExecuteObservedAsync(caller.ServiceProvider, new((_, _) => {
            writes++;
            return Task.CompletedTask;
        }), execution, cancellation.Token);
        try {
            await beforeResolution.Task.WaitAsync(Deadline);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Deadline));
            Assert.Equal(ResourceDispatchOutcome.None, execution.Outcome);
        } finally {
            release.TrySetResult();
        }
        var actor = await host.System.GetAsync(Address);
        await actor.AskAsync<Work, ScopeStamp>(caller.ServiceProvider, new(), timeout: Deadline);
        Assert.Equal(0, writes);
        Assert.Equal(ResourceDispatchOutcome.None, execution.Outcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Abandonment_After_Entry_Returns_Before_The_Selected_Business_Handler_Completes(bool synchronous) {
        const string handlerKey = "routed";
        var entered = Signal();
        var release = Signal();
        await using var host = new Host(actorKey: handlerKey);
        await using var caller = host.Root.CreateAsyncScope();
        using var cancellation = new CancellationTokenSource();
        var execution = new ResourceDispatchExecution();
        var writes = new List<string>();
        var disposed = Signal();
        var call = ExecuteObservedAsync(caller.ServiceProvider, new(async (context, _) => {
            var stamp = context.ServiceProvider.GetRequiredService<ScopeStamp>();
            stamp.Disposed = disposed;
            entered.SetResult();
            if (synchronous) release.Task.GetAwaiter().GetResult();
            else await release.Task;
            writes.Add(stamp.HandlerKey);
        }), execution, cancellation.Token);
        try {
            await entered.Task.WaitAsync(Deadline);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Deadline));
            Assert.Equal(ResourceDispatchOutcome.Reached, execution.Outcome);
            Assert.Empty(writes);
            Assert.False(disposed.Task.IsCompleted);
        } finally {
            release.TrySetResult();
        }
        var actor = await host.System.GetAsync(Address);
        await actor.AskAsync<Work, ScopeStamp>(caller.ServiceProvider, new(), timeout: Deadline);
        Assert.Equal(handlerKey, Assert.Single(writes));
        Assert.Equal(ResourceDispatchOutcome.Committed, execution.Outcome);
        await disposed.Task.WaitAsync(Deadline);
    }

    private static Task<ScopeStamp> ExecuteObservedAsync(IServiceProvider services, Work work, ResourceDispatchExecution execution, CancellationToken ct) =>
        services.GetRequiredService<IRequestExecutor>().ExecuteAsync<Work, ScopeStamp>(work, new(services), null,
            async (handler, request, context, token) => {
                Assert.NotSame(services, context.ServiceProvider);
                var result = await handler.HandleAsync(request, context, token);
                execution.MarkCommitted();
                return result;
            }, ct, execution);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed record Work(Func<AdviceContext, CancellationToken, Task>? Run = null, string Name = "same") : ICommand<ScopeStamp>;
    private sealed record UnboundWork : ICommand<ScopeStamp>;
    private sealed class ScopeStamp : IDisposable
    {
        public string HandlerKey { get; set; } = string.Empty;
        public TaskCompletionSource? Disposed { get; set; }

        public void Dispose() => Disposed?.TrySetResult();
    }

    private sealed class WorkHandler(ScopeStamp stamp, [ServiceKey] string key) : IRequestHandler<Work, ScopeStamp>
    {
        public async Task<ScopeStamp> HandleAsync(Work request, AdviceContext context, CancellationToken ct = default) {
            Assert.Same(stamp, context.ServiceProvider.GetRequiredService<ScopeStamp>());
            stamp.HandlerKey = key;
            if (request.Run is { } run) await run(context, ct);
            return stamp;
        }
    }

    private sealed class Routing<TRequest>(Func<TRequest, IServiceProvider, ActorId?> resolve) : IActorRouting<TRequest>
    {
        public ValueTask<ActorId?> ResolveAsync(TRequest request, IServiceProvider services, CancellationToken ct) =>
            ValueTask.FromResult(resolve(request, services));
    }

    private sealed class Advisor(Func<AdviceContext, Work, RequestHandlerContinuation<ScopeStamp>, CancellationToken, Task<ScopeStamp>> advise)
        : IRequestPipelineAdvisor<Work, ScopeStamp>
    {
        public int Order => 0;

        public Task<ScopeStamp> AdviseAsync(AdviceContext ctx, Work request, RequestHandlerContinuation<ScopeStamp> next, CancellationToken ct) =>
            advise(ctx, request, next, ct);
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly AsyncServiceScope _actorScope;

        public Host(Func<Work, IServiceProvider, ActorId?>? routing = null,
            Func<AdviceContext, Work, RequestHandlerContinuation<ScopeStamp>, CancellationToken, Task<ScopeStamp>>? advisor = null,
            Func<RequestDispatchingActor, IActorContext, Envelope, ValueTask>? turn = null, IActorSystem? target = null,
            string actorKey = Key, bool usesDefaultRoute = false) {
            var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            var services = builder.Services;
            services.AddDispatch();
            services.AddSchemataActor();
            if (target is not null) services.AddSingleton(target);
            services.AddScoped<ScopeStamp>();
            services.AddSingleton(new ActorKey(actorKey));
            services.AddKeyedScoped<IRequestHandler<Work, ScopeStamp>, WorkHandler>(actorKey);
            if (actorKey != Key) {
                if (usesDefaultRoute) {
                    services.AddKeyedScoped<IRequestHandler<Work, ScopeStamp>, WorkHandler>(Key);
                } else {
                    services.AddKeyedScoped<IRequestHandler<Work, ScopeStamp>, WrongHandler>(Key);
                }
            }
            services.AddSingleton<IActorRouting<Work>>(new Routing<Work>(routing ?? ((_, _) => Address)));
            services.AddSingleton<IRequestRoute<Work, ScopeStamp>>(new ActorRequestRoute<Work, ScopeStamp>(Key));
            services.AddSingleton<IActorRouting<UnboundWork>>(new Routing<UnboundWork>((_, _) => Address));
            services.AddSingleton<IRequestRoute<UnboundWork, ScopeStamp>>(new ActorRequestRoute<UnboundWork, ScopeStamp>(Key));
            services.AddKeyedScoped<IRequestHandler<UnboundWork, ScopeStamp>>(Key,
                (provider, _) => new DefaultUnboundWorkHandler(provider.GetRequiredService<ScopeStamp>()));
            if (advisor is not null) services.AddSingleton<IRequestPipelineAdvisor<Work, ScopeStamp>>(new Advisor(advisor));
            Application = builder.Build();
            _actorScope = Root.CreateAsyncScope();
            Func<RequestDispatchingActor, IActorContext, Envelope, ValueTask> receive = (run, ctx, envelope) => {
                Turns++;
                return turn is null ? run.OnReceiveAsync(ctx, envelope) : turn(run, ctx, envelope);
            };
            Root.GetRequiredService<IActorRegistry>().Register(Address.Type, new(typeof(TurnActor), [receive]));
        }

        public IActorSystem System => _actorScope.ServiceProvider.GetRequiredService<IActorSystem>();
        public IHost Application { get; }
        public IServiceProvider Root => Application.Services;
        public int Turns { get; private set; }

        public async ValueTask DisposeAsync() {
            await _actorScope.DisposeAsync();
            Application.Dispose();
        }
    }

    private sealed class DefaultUnboundWorkHandler(ScopeStamp stamp) : IRequestHandler<UnboundWork, ScopeStamp>
    {
        public Task<ScopeStamp> HandleAsync(UnboundWork request, AdviceContext context, CancellationToken ct = default) =>
            Task.FromResult(stamp);
    }

    private sealed class WrongHandler : IRequestHandler<Work, ScopeStamp>
    {
        public Task<ScopeStamp> HandleAsync(Work request, AdviceContext context, CancellationToken ct = default) =>
            throw new InvalidOperationException("wrong handler");
    }

    public sealed record ActorKey(string Value);

    public sealed class TurnActor(Func<RequestDispatchingActor, IActorContext, Envelope, ValueTask> receive, ActorKey key) : IActor
    {
        private readonly RequestDispatchingActor _inner = new(key.Value);

        public ValueTask OnStartedAsync(IActorContext ctx) => _inner.OnStartedAsync(ctx);
        public ValueTask OnReceiveAsync(IActorContext ctx, Envelope envelope) => receive(_inner, ctx, envelope);
        public ValueTask OnStoppedAsync(IActorContext ctx) => _inner.OnStoppedAsync(ctx);
        public ValueTask<bool> OnFailedAsync(IActorContext ctx, Exception ex) => _inner.OnFailedAsync(ctx, ex);
    }
}
