using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch.Advisors;
using Schemata.Dispatch.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Dispatch.Integration.Tests;

public class RequestDispatcherShould
{
    [Fact]
    public async Task Dispatch_ForACommand_RunsThePipelineChainAroundTheHandler() {
        var trail = new List<string>();
        var widgets = new Dictionary<string, int> { ["old"] = 42 };
        using var scope = BuildScope(services => {
            services.AddSingleton<IRequestHandler<RenameWidget, string>>(new RenamingHandler(widgets, trail));
            services.AddSingleton<IRequestPipelineAdvisor<RenameWidget, string>>(new TracingPipelineAdvisor(trail));
        });

        var result = await scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
                                 .SendAsync<RenameWidget, string>(new("hub"));

        Assert.Equal("hub::after", result);
        Assert.Equal(["before", "handler", "after"], trail);
        Assert.Equal(KeyValuePair.Create("hub", 42), Assert.Single(widgets));
    }

    [Fact]
    public async Task Dispatch_ForAQuery_RunsThePipelineChain() {
        var trail   = new List<string>();
        var advisor = new QueryTracingPipelineAdvisor("query-advisor", trail);
        var handler = new Mock<IRequestHandler<CountWidgets, int>>();
        handler.Setup(h => h.HandleAsync(It.IsAny<CountWidgets>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync(7);

        using var scope = BuildScope(services => {
            services.AddSingleton<IRequestHandler<CountWidgets, int>>(handler.Object);
            services.AddSingleton<IRequestPipelineAdvisor<CountWidgets, int>>(advisor);
        });

        var result = await scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
                                 .SendAsync<CountWidgets, int>(new());

        Assert.Equal(7, result);
        Assert.Equal(["query-advisor"], trail);
        handler.Verify(h => h.HandleAsync(It.IsAny<CountWidgets>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Dispatch_ForAPlainRequest_RunsNoPipelineChain() {
        var advisor = new RecordingPlainPipelineAdvisor();
        var handler = new Mock<IRequestHandler<PlainRequest, string>>();
        handler.Setup(h => h.HandleAsync(It.IsAny<PlainRequest>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync("echo");

        using var scope = BuildScope(services => {
            services.AddSingleton<IRequestHandler<PlainRequest, string>>(handler.Object);
            services.AddSingleton<IRequestPipelineAdvisor<PlainRequest, string>>(advisor);
        });

        var result = await scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
                                 .SendAsync<PlainRequest, string>(new("echo"));

        Assert.Equal("echo", result);
        Assert.False(advisor.Ran);
    }

    [Fact]
    public async Task Dispatch_WhenAnAdvisorShortCircuits_ReturnsItsResponseWithoutInvokingTheHandler() {
        var trail   = new List<string>();
        var advisor = new OrderedRenameAdvisor(0, "short", trail, callNext: false);
        var handler = new Mock<IRequestHandler<RenameWidget, string>>();

        using var scope = BuildScope(services => {
            services.AddSingleton<IRequestHandler<RenameWidget, string>>(handler.Object);
            services.AddSingleton<IRequestPipelineAdvisor<RenameWidget, string>>(advisor);
        });

        var result = await scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
                                 .SendAsync<RenameWidget, string>(new("hub"));

        Assert.Equal("short:short", result);
        handler.Verify(h => h.HandleAsync(It.IsAny<RenameWidget>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Dispatch_WhenAnAdvisorShortCircuitsWithNoHandlerRegistered_DoesNotThrowMissingHandler() {
        var advisor = new OrderedRenameAdvisor(0, "short", [], callNext: false);

        using var scope = BuildScope(services =>
            services.AddSingleton<IRequestPipelineAdvisor<RenameWidget, string>>(advisor));

        var result = await scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
                                 .SendAsync<RenameWidget, string>(new("hub"));

        Assert.Equal("short:short", result);
    }

    [Fact]
    public async Task Dispatch_WhenAnAdvisorThrows_SurfacesTheAdvisorsOwnException() {
        var handler = new Mock<IRequestHandler<RenameWidget, string>>();

        using var scope = BuildScope(services => {
            services.AddSingleton<IRequestHandler<RenameWidget, string>>(handler.Object);
            services.AddSingleton<IRequestPipelineAdvisor<RenameWidget, string>>(
                new ThrowingRenameAdvisor(new NotSupportedException("advisor-defined")));
        });

        var error = await Assert.ThrowsAsync<NotSupportedException>(
            () => scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
                       .SendAsync<RenameWidget, string>(new("hub")));

        Assert.Equal("advisor-defined", error.Message);
        handler.Verify(h => h.HandleAsync(It.IsAny<RenameWidget>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Dispatch_WithNoHandlerRegistered_Throws() {
        using var scope = BuildScope(_ => { });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
                       .SendAsync<RenameWidget, string>(new("hub")));

        Assert.Equal($"No request handler registered for request type '{typeof(RenameWidget).FullName}'.", error.Message);
    }

    [Fact]
    public async Task Dispatch_WithTwoHandlersRegistered_Throws() {
        using var scope = BuildScope(services => {
            services.AddSingleton<IRequestHandler<RenameWidget, string>>(new Mock<IRequestHandler<RenameWidget, string>>().Object);
            services.AddSingleton<IRequestHandler<RenameWidget, string>>(new Mock<IRequestHandler<RenameWidget, string>>().Object);
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
                       .SendAsync<RenameWidget, string>(new("hub")));

        Assert.Equal(
            $"Multiple request handlers registered for request type '{typeof(RenameWidget).FullName}'. Expected exactly one.",
            error.Message);
    }

    [Fact]
    public async Task Dispatch_ForAResultlessCommand_InvokesTheHandlerWithoutNamingUnit() {
        var handler = new Mock<IRequestHandler<RetireWidget, Unit>>();
        handler.Setup(h => h.HandleAsync(It.IsAny<RetireWidget>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync(Unit.Value);

        using var scope = BuildScope(services =>
            services.AddSingleton<IRequestHandler<RetireWidget, Unit>>(handler.Object));

        await scope.ServiceProvider.GetRequiredService<IRequestDispatcher>().SendAsync(new RetireWidget("hub"));

        handler.Verify(h => h.HandleAsync(It.IsAny<RetireWidget>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Dispatch_PassesOneContext_SharedWithAdvisorAndHandler() {
        var advisor = new OrderedRenameAdvisor(0, "advisor", [], callNext: true);
        AdviceContext? seenInHandler = null;
        var handler = new Mock<IRequestHandler<RenameWidget, string>>();
        handler.Setup(h => h.HandleAsync(It.IsAny<RenameWidget>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
               .Returns((RenameWidget _, AdviceContext context, CancellationToken _) => {
                    seenInHandler = context;
                    return Task.FromResult("hub");
                });

        using var scope = BuildScope(services => {
            services.AddSingleton<IRequestHandler<RenameWidget, string>>(handler.Object);
            services.AddSingleton<IRequestPipelineAdvisor<RenameWidget, string>>(advisor);
        });

        await scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
                   .SendAsync<RenameWidget, string>(new("hub"));

        Assert.NotNull(seenInHandler);
        Assert.Same(advisor.ObservedContext, seenInHandler);
    }

    [Fact]
    public async Task NestedDispatch_RunsOnItsOwnContext_AndLeavesTheOuterContextUntouched() {
        var outerSeen  = (AdviceContext?)null;
        var innerSeen  = (AdviceContext?)null;
        var innerHandler = new DelegatingHandler(context => innerSeen = context);
        var outerHandler = new NestedDispatchHandler(context => outerSeen = context);

        using var scope = BuildScope(services => {
            services.AddSingleton<IRequestHandler<CountWidgets, int>>(innerHandler);
            services.AddSingleton<IRequestHandler<RenameWidget, string>>(outerHandler);
        });

        var result = await scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
                                .SendAsync<RenameWidget, string>(new("hub"));

        Assert.Equal("renamed", result);
        Assert.NotNull(outerSeen);
        Assert.NotNull(innerSeen);
        Assert.NotSame(outerSeen, innerSeen);
        Assert.Same(scope.ServiceProvider, outerSeen.ServiceProvider);
        Assert.Same(outerSeen.ServiceProvider, innerSeen.ServiceProvider);
    }

    [Fact]
    public async Task NestedDispatch_WhenAnAdvisorShortCircuits_DoesNotSendOrConstructTheHandler() {
        var outbound = new Mock<IRequestDispatcher>(MockBehavior.Strict);
        using var scope = BuildScope(services => {
            services.AddSingleton(outbound.Object);
            services.AddScoped<IRequestHandler<RenameWidget, string>>(
                _ => throw new InvalidOperationException("handler constructed"));
            services.AddScoped<IRequestRoute<RenameWidget, string>>(
                _ => throw new InvalidOperationException("route constructed"));
            services.AddSingleton<IRequestPipelineAdvisor<RenameWidget, string>>(new ShortCircuitPipelineAdvisor("held"));
        });

        var parent = new AdviceContext(scope.ServiceProvider);
        var executor = scope.ServiceProvider.GetRequiredService<IRequestExecutor>();

        Assert.Equal("held", await executor.ExecuteAsync<RenameWidget, string>(new("hub"), parent, default));
        outbound.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task NestedDispatch_ForAPlainRequest_RejectsInvalidInputBeforeResolvingAMissingHandler() {
        var outbound = new Mock<IRequestDispatcher>(MockBehavior.Strict);
        using var scope = BuildScope(services => {
            services.AddSingleton(outbound.Object);
            services.AddScoped<IRequestPipelineAdvisor<PlainRequest, string>>(
                _ => throw new InvalidOperationException("ordinary advisor constructed"));
            services.AddKeyedSingleton<IRequestPipelineAdvisor<PlainRequest, string>>(
                RequestPipelineStages.Validation, new PlainValueValidationAdvisor());
        });

        var parent = new AdviceContext(scope.ServiceProvider);
        var executor = scope.ServiceProvider.GetRequiredService<IRequestExecutor>();

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            executor.ExecuteAsync<PlainRequest, string>(new(" "), parent, default));

        Assert.Equal("Value", error.ParamName);
        outbound.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Routing_ReceivesTheParentOnlyForNestedRequests() {
        var route = new Mock<IRequestRoute<PlainRequest, string>>(MockBehavior.Strict);
        using var scope = BuildScope(services => services.AddSingleton(route.Object));
        var parent = new AdviceContext(scope.ServiceProvider);
        var request = new PlainRequest("hub");
        route.Setup(value => value.InvokeAsync(request, It.IsAny<AdviceContext>(), null, default, null, null))
             .ReturnsAsync("root route");
        route.Setup(value => value.InvokeAsync(request, It.IsAny<AdviceContext>(), parent, default, null, null))
             .ReturnsAsync("nested route");

        var executor = scope.ServiceProvider.GetRequiredService<IRequestExecutor>();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        Assert.Equal("root route", await dispatcher.SendAsync<PlainRequest, string>(request));
        Assert.Equal("nested route", await executor.ExecuteAsync<PlainRequest, string>(request, parent, default));
    }

    [Fact]
    public async Task ParallelDispatches_RunOnDistinctContexts() {
        var observed = new List<AdviceContext>();
        var handler  = new DelegatingHandler(context => {
            lock (observed) observed.Add(context);
        });

        using var scope = BuildScope(services =>
            services.AddSingleton<IRequestHandler<CountWidgets, int>>(handler));

        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        await Task.WhenAll(
            dispatcher.SendAsync<CountWidgets, int>(new()),
            dispatcher.SendAsync<CountWidgets, int>(new()));

        Assert.Equal(2, observed.Count);
        Assert.NotSame(observed[0], observed[1]);
    }

    [Fact]
    public async Task Dispatch_RunsPipelineAdvisorsInAscendingOrder_AndAnEarlyShortCircuitStopsTheChain() {
        var trail = new List<string>();
        var widgets = new Dictionary<string, int> { ["old"] = 42 };

        using var scope = BuildScope(services => {
            services.AddSingleton<IRequestHandler<RenameWidget, string>>(new RenamingHandler(widgets, trail));
            // Registered out of order on purpose: the pipeline sorts by Order, not by registration.
            services.AddSingleton<IRequestPipelineAdvisor<RenameWidget, string>>(
                new OrderedRenameAdvisor(30, "third", trail, callNext: true));
            services.AddSingleton<IRequestPipelineAdvisor<RenameWidget, string>>(
                new OrderedRenameAdvisor(10, "first", trail, callNext: true));
            services.AddSingleton<IRequestPipelineAdvisor<RenameWidget, string>>(
                new OrderedRenameAdvisor(20, "second", trail, callNext: false));
        });

        var result = await scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
                                 .SendAsync<RenameWidget, string>(new("hub"));

        Assert.Equal("second:short", result);
        Assert.Equal(["first:before", "second:before", "first:after"], trail);
        Assert.Equal(KeyValuePair.Create("old", 42), Assert.Single(widgets));
    }

    [Fact]
    public async Task Dispatch_WithAHandlerKey_RunsOrderedWrapsAndValidationAroundTheInnerHandler() {
        var trail = new List<string>();
        var widgets = new Dictionary<string, int> { ["old"] = 42 };
        var first = new OrderedRenameAdvisor(20, "first", trail, callNext: true);
        var validation = new OrderedRenameAdvisor(20, "validation", trail, callNext: true);
        var last = new OrderedRenameAdvisor(30, "last", trail, callNext: true);
        var wrapper = new Mock<IRequestHandler<RenameWidget, string>>(MockBehavior.Strict);
        wrapper.Setup(handler => handler.HandleAsync(It.IsAny<RenameWidget>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
               .Throws(new InvalidOperationException("actor self-ask"));

        using var scope = BuildScope(services => {
            services.AddSingleton<IRequestHandler<RenameWidget, string>>(wrapper.Object);
            services.AddKeyedScoped<IRequestHandler<RenameWidget, string>>("inner",
                (_, _) => new RenamingHandler(widgets, trail));
            services.AddSingleton<IRequestPipelineAdvisor<RenameWidget, string>>(last);
            services.AddSingleton<IRequestPipelineAdvisor<RenameWidget, string>>(first);
            services.AddKeyedSingleton<IRequestPipelineAdvisor<RenameWidget, string>>(
                RequestPipelineStages.Validation, validation);
        });

        var executor = scope.ServiceProvider.GetRequiredService<IRequestExecutor>();
        var parent = new AdviceContext(scope.ServiceProvider);

        var selfAsk = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            executor.StartAsync<RenameWidget, string>(new("new"), scope.ServiceProvider, default));
        Assert.Equal("actor self-ask", selfAsk.Message);
        trail.Clear();

        var result = await executor.ExecuteAsync<RenameWidget, string>(new("new"), parent, "inner", null, default);

        Assert.Equal("new", result);
        Assert.False(widgets.ContainsKey("old"));
        Assert.Equal(42, widgets["new"]);
        Assert.Equal([
            "first:before", "validation:before", "last:before", "handler",
            "last:after", "validation:after", "first:after",
        ], trail);
        Assert.Same(first.ObservedContext, validation.ObservedContext);
        Assert.Same(first.ObservedContext, last.ObservedContext);
    }

    [Fact]
    public async Task Dispatch_WithAHandlerKey_WhenShortCircuited_DoesNotConstructTheKeyedHandler() {
        using var scope = BuildScope(services => {
            services.AddKeyedScoped<IRequestHandler<RenameWidget, string>>("inner",
                (_, _) => throw new InvalidOperationException("handler constructed"));
            services.AddScoped<IRequestRoute<RenameWidget, string>>(
                _ => throw new InvalidOperationException("route constructed"));
            services.AddSingleton<IRequestPipelineAdvisor<RenameWidget, string>>(
                new OrderedRenameAdvisor(0, "cached", [], callNext: false));
        });

        var result = await scope.ServiceProvider.GetRequiredService<IRequestExecutor>()
                                .ExecuteAsync<RenameWidget, string>(new("new"), new(scope.ServiceProvider), "inner", null, default);

        Assert.Equal("cached:short", result);
    }

    [Fact]
    public async Task Dispatch_WithAMissingHandlerKey_PropagatesTheRequiredKeyedServiceError() {
        using var scope = BuildScope(services =>
            services.AddSingleton<IRequestHandler<RenameWidget, string>>(
                new Mock<IRequestHandler<RenameWidget, string>>(MockBehavior.Strict).Object));
        var expected = Assert.Throws<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredKeyedService<IRequestHandler<RenameWidget, string>>("missing"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<IRequestExecutor>()
                 .ExecuteAsync<RenameWidget, string>(new("new"), new(scope.ServiceProvider), "missing", null, default));

        Assert.Equal(expected.Message, error.Message);
    }

    [Fact]
    public async Task Dispatch_WithAPlainRequestAndHandlerKey_ValidatesBeforeHandlerResolution() {
        using var scope = BuildScope(services => {
            services.AddKeyedScoped<IRequestHandler<PlainRequest, string>>("inner",
                (_, _) => throw new InvalidOperationException("handler constructed"));
            services.AddScoped<IRequestPipelineAdvisor<PlainRequest, string>>(
                _ => throw new InvalidOperationException("ordinary wrap constructed"));
            services.AddKeyedSingleton<IRequestPipelineAdvisor<PlainRequest, string>>(
                RequestPipelineStages.Validation, new PlainValueValidationAdvisor());
        });

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            scope.ServiceProvider.GetRequiredService<IRequestExecutor>()
                 .ExecuteAsync<PlainRequest, string>(new(" "), new(scope.ServiceProvider), "inner", null, default));

        Assert.Equal("Value", error.ParamName);
    }

    [Fact]
    public Task Boundary_ForAPlainRequest_ObservesOnlyEnteredHandlers() =>
        AssertHandlerBoundaryAsync(new PlainRequest("reject"), new PlainRequest("run"), new PlainRequest("fail"));

    [Fact]
    public Task Boundary_ForACommand_ObservesOnlyEnteredHandlers() =>
        AssertHandlerBoundaryAsync(new RenameWidget("reject"), new RenameWidget("run"), new RenameWidget("fail"));

    private static async Task AssertHandlerBoundaryAsync<TRequest>(TRequest rejected, TRequest accepted, TRequest failing)
        where TRequest : IRequest<string> {
        var rejection = new ArgumentException("Rejected by validation.");
        var failure = new InvalidOperationException("Business operation failed.");
        var validation = new Mock<IRequestPipelineAdvisor<TRequest, string>>();
        validation.Setup(advisor => advisor.AdviseAsync(
                       It.IsAny<AdviceContext>(), It.IsAny<TRequest>(), It.IsAny<RequestHandlerContinuation<string>>(), default))
                  .Returns((AdviceContext _, TRequest request, RequestHandlerContinuation<string> next, CancellationToken ct) =>
                      ReferenceEquals(request, rejected) ? throw rejection : next(ct));

        var handler = new Mock<IRequestHandler<TRequest, string>>(MockBehavior.Strict);
        handler.Setup(value => value.HandleAsync(accepted, It.IsAny<AdviceContext>(), default)).ReturnsAsync("accepted");
        handler.Setup(value => value.HandleAsync(failing, It.IsAny<AdviceContext>(), default)).ThrowsAsync(failure);

        using var scope = BuildScope(services => {
            services.AddKeyedSingleton<IRequestPipelineAdvisor<TRequest, string>>(RequestPipelineStages.Validation, validation.Object);
            services.AddKeyedSingleton<IRequestHandler<TRequest, string>>("present", handler.Object);
            services.AddScoped<IRequestRoute<TRequest, string>>(_ => throw new InvalidOperationException("keyed requests cannot route"));
        });
        var parent = new AdviceContext(scope.ServiceProvider);
        var executor = scope.ServiceProvider.GetRequiredService<IRequestExecutor>();
        var entries = 0;
        RequestHandlerBoundary<TRequest, string> boundary = (selected, request, context, ct) => {
            entries++;
            return selected.HandleAsync(request, context, ct);
        };

        Assert.Same(rejection, await Assert.ThrowsAsync<ArgumentException>(() =>
            executor.ExecuteAsync<TRequest, string>(rejected, parent, "missing", boundary, default)));
        var expected = Assert.Throws<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredKeyedService<IRequestHandler<TRequest, string>>("missing"));
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            executor.ExecuteAsync<TRequest, string>(accepted, parent, "missing", boundary, default));
        Assert.Equal(expected.Message, missing.Message);
        Assert.Equal(0, entries);

        Assert.Equal("accepted", await executor.ExecuteAsync<TRequest, string>(accepted, parent, "present", boundary, default));
        Assert.Equal(1, entries);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() =>
            executor.ExecuteAsync<TRequest, string>(failing, parent, "present", boundary, default)));
        Assert.Equal(2, entries);
    }

    [Fact]
    public async Task Tail_Rejects_Mismatched_Payload_And_Response_Before_Resolving_The_Handler() {
        var trail = new List<string>();
        var widgets = new Dictionary<string, int> { ["old"] = 42 };
        using var scope = BuildScope(services => services
            .AddKeyedScoped<IRequestHandler<RenameWidget, string>>("rename", (_, _) => {
                trail.Add("resolved");
                return new RenamingHandler(widgets, trail);
            }));
        var context = new AdviceContext(scope.ServiceProvider);

        var wrongPayload = await Assert.ThrowsAsync<InvalidOperationException>(() => RequestTail.InvokeAsync(
            typeof(RenameWidget), typeof(string), new PlainRequest("hub"), "rename", context, default));
        Assert.Contains("not assignable", wrongPayload.Message, StringComparison.Ordinal);
        var wrongResponse = await Assert.ThrowsAsync<InvalidOperationException>(() => RequestTail.InvokeAsync(
            typeof(RenameWidget), typeof(int), new RenameWidget("hub"), "rename", context, default));
        Assert.Contains("does not declare", wrongResponse.Message, StringComparison.Ordinal);

        Assert.Empty(trail);
        Assert.Equal(KeyValuePair.Create("old", 42), Assert.Single(widgets));
        Assert.Equal("hub", await RequestTail.InvokeAsync(
            typeof(RenameWidget), typeof(string), new RenameWidget("hub"), "rename", context, default));
        Assert.Equal(["resolved", "handler"], trail);
        Assert.Equal(KeyValuePair.Create("hub", 42), Assert.Single(widgets));
    }

    [Fact]
    public async Task Abandoned_Continuation_Does_Not_Enter_The_Business_Handler() {
        var trail = new List<string>();
        var widgets = new Dictionary<string, int> { ["old"] = 42 };
        using var scope = BuildScope(services => services.AddKeyedSingleton<IRequestHandler<RenameWidget, string>>(
            "rename", new RenamingHandler(widgets, trail)));
        var continuation = new RequestContinuation<RenameWidget, string>(new("hub"),
            (handler, request, context, ct) => handler.HandleAsync(request, context, ct));

        continuation.Abandon();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RequestTail.InvokeAsync(
            continuation.GetType(), typeof(string), continuation, "rename", new(scope.ServiceProvider), default));
        Assert.Empty(trail);
        Assert.Equal(KeyValuePair.Create("old", 42), Assert.Single(widgets));
    }

    [Fact]
    public async Task Entered_Continuation_Allows_Abandonment_And_Rejects_Second_Entry_While_The_Handler_Blocks() {
        var deadline = TimeSpan.FromSeconds(10);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var trail = new List<string>();
        var widgets = new Dictionary<string, int> { ["old"] = 42 };
        var handler = new RenamingHandler(widgets, trail, () => {
            entered.TrySetResult();
            release.Wait();
        });
        using var scope = BuildScope(services => services.AddKeyedSingleton<IRequestHandler<RenameWidget, string>>("rename", handler));
        var continuation = new RequestContinuation<RenameWidget, string>(new("hub"),
            (selected, request, context, ct) => selected.HandleAsync(request, context, ct));

        var first = Task.Run(InvokeAsync);
        try {
            await entered.Task.WaitAsync(deadline);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Run(InvokeAsync).WaitAsync(deadline));
            await Task.Run(continuation.Abandon).WaitAsync(deadline);
        } finally {
            release.Set();
            await first.WaitAsync(deadline);
        }

        Assert.Equal("hub", await first);
        Assert.Equal("handler", Assert.Single(trail));
        Assert.Equal(KeyValuePair.Create("hub", 42), Assert.Single(widgets));

        Task<object?> InvokeAsync() => RequestTail.InvokeAsync(
            continuation.GetType(), typeof(string), continuation, "rename", new(scope.ServiceProvider), default);
    }

    private sealed class RenamingHandler(Dictionary<string, int> widgets, List<string> trail, Action? enter = null)
        : IRequestHandler<RenameWidget, string>
    {
        public Task<string> HandleAsync(RenameWidget request, AdviceContext context, CancellationToken ct = default) {
            enter?.Invoke();
            widgets.Add(request.Name, widgets["old"]);
            widgets.Remove("old");
            trail.Add("handler");
            return Task.FromResult(request.Name);
        }
    }

    private sealed class DelegatingHandler(Action<AdviceContext> observe) : IRequestHandler<CountWidgets, int>
    {
        public Task<int> HandleAsync(CountWidgets request, AdviceContext context, CancellationToken ct = default) {
            observe(context);
            return Task.FromResult(7);
        }
    }

    private sealed class NestedDispatchHandler(Action<AdviceContext> observe) : IRequestHandler<RenameWidget, string>
    {
        public async Task<string> HandleAsync(RenameWidget request, AdviceContext context, CancellationToken ct = default) {
            observe(context);
            await context.ServiceProvider.GetRequiredService<IRequestExecutor>()
                         .ExecuteAsync<CountWidgets, int>(new(), context, ct);
            return "renamed";
        }
    }

    private sealed class PlainValueValidationAdvisor : IRequestPipelineAdvisor<PlainRequest, string>
    {
        public int Order => 0;

        public Task<string> AdviseAsync(
            AdviceContext ctx,
            PlainRequest request,
            RequestHandlerContinuation<string> next,
            CancellationToken ct = default) {
            if (string.IsNullOrWhiteSpace(request.Value)) {
                throw new ArgumentException("A value is required.", nameof(request.Value));
            }

            return next(ct);
        }
    }

    private static DispatchScope BuildScope(Action<IServiceCollection> configure) {
        var services = new ServiceCollection();
        services.AddDispatch();
        configure(services);
        return new(services.BuildServiceProvider());
    }

    private sealed class DispatchScope(ServiceProvider root) : IDisposable
    {
        private readonly IServiceScope _scope = root.CreateScope();

        public IServiceProvider ServiceProvider => _scope.ServiceProvider;

        public void Dispose() {
            try {
                _scope.Dispose();
            } finally {
                root.Dispose();
            }
        }
    }
}
