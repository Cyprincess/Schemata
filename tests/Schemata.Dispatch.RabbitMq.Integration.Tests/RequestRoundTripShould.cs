using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Core;
using Schemata.Dispatch.Advisors;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Event.Skeleton;
using Schemata.Transport.RabbitMq;
using Xunit;

namespace Schemata.Dispatch.RabbitMq.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class RequestRoundTripShould
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 19, 14, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Execute_On_Worker_With_Restored_Scope_Order_Ignore_Unprotected_Headers_And_Never_Call_Client_Handler() {
        using var broker = new BrokerPair();
        var trail        = new List<string>();
        using var guard = new CancellationTokenSource(TestDeadline);

        // Tamper unprotected AMQP headers on the wire with a different tenant: worker MUST see only verified protected context.
        broker.MutateInboundRequestProperties = props => {
            props.Headers ??= new Dictionary<string, object?>();
            props.Headers[MessageContextHeaders.Prefix + "scope"] = Encoding.UTF8.GetBytes("forged-tenant");
        };

        var clientServices = new ServiceCollection();
        broker.ConfigureClient(clientServices);
        clientServices.AddRequestContract<ProbeRequest, string>("probe.v1.get");
        clientServices.AddScoped<ScopedContextState>();
        clientServices.AddSingleton<IMessageContextPropagator, ScopePropagator>();
        clientServices.AddScoped<IRequestHandler<ProbeRequest, string>, ThrowingClientHandler>();

        var workerServices = new ServiceCollection();
        broker.ConfigureWorker(workerServices);
        workerServices.AddRequestContract<ProbeRequest, string>("probe.v1.get");
        workerServices.AddSingleton(trail);
        workerServices.AddScoped<ScopedContextState>();
        workerServices.AddScoped<RecordingDisposable>();
        workerServices.AddSingleton<IMessageContextPropagator>(new WorkerScopePropagator(trail));
        workerServices.AddScoped<IRequestPipelineAdvisor<ProbeRequest, string>, ValidationTrailAdvisor>();
        workerServices.AddScoped<IRequestHandler<ProbeRequest, string>, WorkerProbeHandler>();
        var workerBuilder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        workerBuilder.UseEvent()
                     .RegisterEvent<ProbeObserved>("probe.v1.observed")
                     .UseProducer(producer => producer.UseInProcess())
                     .UseConsumer(consumer => consumer.UseInProcess())
                     .UseHandler<ProbeObserved, WorkerEventHandler>();
        workerBuilder.Invoke(workerServices);

        await using var clientRoot = clientServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var workerRoot = workerServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        await broker.RunWorkerAsync(workerRoot, TestDeadline, guard.Token, async ct => {
            await using var scopeA = clientRoot.CreateAsyncScope();
            scopeA.ServiceProvider.GetRequiredService<ScopedContextState>().Value = "scope-a";
            var dispatcher = scopeA.ServiceProvider.GetRequiredService<IRequestDispatcher>();

            var done = dispatcher.SendAsync<ProbeRequest, string>(new(), ct);
            await DeliverAsync(broker, done, ct);
            await broker.ReplyAsync(ct);

            Assert.Equal("scope-a", await done);
            var firstTag = Assert.Single(broker.Requests).DeliveryTag;
            Assert.Equal(firstTag, await broker.WaitForAckAsync(firstTag, TestDeadline, ct));
            Assert.Empty(broker.Rejections);
            Assert.Equal(["restore", "validate", "handle", "restore", "event:scope-a", "dispose"], trail);

            // Switch context in the same host (second scope -> scope-b).
            trail.Clear();
            await using var scopeB = clientRoot.CreateAsyncScope();
            scopeB.ServiceProvider.GetRequiredService<ScopedContextState>().Value = "scope-b";
            var releaseAck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            broker.OnBeforeAckAsync = (_, token) => releaseAck.Task.WaitAsync(token);
            var doneB = scopeB.ServiceProvider.GetRequiredService<IRequestDispatcher>().SendAsync<ProbeRequest, string>(new(), ct);
            var delivery = broker.DeliverAsync(ct);
            try {
                await broker.ReplyAsync(ct);
                Assert.Equal("scope-b", await doneB.WaitAsync(ct));
                var secondTag = broker.Requests[1].DeliveryTag;
                Assert.NotEqual(firstTag, secondTag);
                var matchingAck = broker.WaitForAckAsync(secondTag, TestDeadline, ct);
                Assert.False(matchingAck.IsCompleted);

                releaseAck.TrySetResult();
                await delivery.WaitAsync(ct);
                Assert.Equal(secondTag, await matchingAck);
                Assert.Equal(["restore", "validate", "handle", "restore", "event:scope-b", "dispose"], trail);
                Assert.Equal([firstTag, secondTag], broker.Acknowledgements);
                Assert.Empty(broker.Rejections);
            } finally {
                releaseAck.TrySetResult();
            }
        });
    }

    [Theory]
    [InlineData("authenticated", null)]
    [InlineData("anonymous", "provided")]
    [InlineData("missing", null)]
    public async Task Round_Trip_Nullable_Values_And_Verified_Callers_In_Class_And_Struct_Payloads(
        string callerState, string? value
    ) {
        using var broker = new BrokerPair(autoForward: true);
        var clientServices = new ServiceCollection();
        broker.ConfigureClient(clientServices);
        RegisterContracts(clientServices);
        var workerServices = new ServiceCollection();
        broker.ConfigureWorker(workerServices);
        RegisterContracts(workerServices);
        workerServices.AddScoped<IRequestHandler<NullableClassRequest, NullableClassReply>, NullableEchoHandler>();
        workerServices.AddScoped<IRequestHandler<NullableStructRequest, NullableStructReply>, NullableEchoHandler>();

        await using var client = clientServices.BuildServiceProvider();
        await using var worker = workerServices.BuildServiceProvider();
        await broker.RunWorkerAsync(worker, TestDeadline, CancellationToken.None, async ct => {
            await using var scope = client.CreateAsyncScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            var principal = callerState switch {
                "authenticated" => new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, "alice")], "Bearer")),
                "anonymous" => new ClaimsPrincipal(new ClaimsIdentity()),
                _ => null,
            };
            var expectedCaller = callerState == "authenticated" ? "alice" : callerState;

            var classCall = dispatcher.SendAsync<NullableClassRequest, NullableClassReply>(
                new() { Optional = value, Required = value, Principal = principal }, ct);
            var classReply = await broker.ObserveDispatchAsync(classCall, ct);
            Assert.Equal((value, value, expectedCaller), (classReply.Optional, classReply.Required, classReply.Caller));

            var structCall = dispatcher.SendAsync<NullableStructRequest, NullableStructReply>(
                new() { Optional = value, Required = value, Principal = principal }, ct);
            var structReply = await broker.ObserveDispatchAsync(structCall, ct);
            Assert.Equal((value, value, expectedCaller), (structReply.Optional, structReply.Required, structReply.Caller));
        });

        static void RegisterContracts(IServiceCollection services) {
            services.AddRequestContract<NullableClassRequest, NullableClassReply>("test.nullable-class");
            services.AddRequestContract<NullableStructRequest, NullableStructReply>("test.nullable-struct");
        }
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("domain-failures")]
    [InlineData("disposal")]
    [InlineData("lost-replies")]
    public async Task Distinguish_Verified_Identities_And_Remote_Execution_Outcomes(string scenario) {
        using var broker = new BrokerPair();
        var clock        = new ControllableTime(BaseTime);
        using var guard = new CancellationTokenSource(TestDeadline);
        var mode         = "ok";
        var throwOnDispose = false;
        var execCount    = 0;

        var clientServices = new ServiceCollection();
        broker.ConfigureClient(clientServices, o => o.RequestTimeoutMs = 5_000);
        clientServices.AddSingleton<TimeProvider>(clock);
        clientServices.AddRequestContract<EchoCallerRequest, string?>("test.v1.echo-caller");

        var workerServices = new ServiceCollection();
        broker.ConfigureWorker(workerServices, o => o.RequestTimeoutMs = 5_000);
        workerServices.AddSingleton<TimeProvider>(clock);
        workerServices.AddRequestContract<EchoCallerRequest, string?>("test.v1.echo-caller");
        workerServices.AddScoped<ConditionalDisposable>(_ => new ConditionalDisposable(() => throwOnDispose));
        workerServices.AddScoped<IRequestPipelineAdvisor<EchoCallerRequest, string?>>(_ => new ShortCircuitAdvisor(() => mode));
        workerServices.AddScoped<IRequestHandler<EchoCallerRequest, string?>>(sp => new EchoCallerHandler(
            sp.GetRequiredService<ConditionalDisposable>(),
            () => mode,
            () => Interlocked.Increment(ref execCount)));

        await using var clientRoot = clientServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var workerRoot = workerServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        await broker.RunWorkerAsync(workerRoot, TestDeadline, guard.Token, async ct => {
            await using var scope = clientRoot.CreateAsyncScope();
            var dispatcher        = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

            var authPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "alice"), new Claim(ClaimTypes.Role, "operator")], "Bearer"));
            if (scenario == "identity") {
                // 1. Missing identity (null) -> returns null cleanly.
                var nullCall = dispatcher.SendAsync<EchoCallerRequest, string?>(new EchoCallerRequest("x") { Principal = null }, ct);
                await DeliverAsync(broker, nullCall, ct);
                await broker.ReplyAsync(ct);
                Assert.Null(await nullCall);

                // 2. Anonymous identity -> non-null unauthenticated principal.
                var anonCall = dispatcher.SendAsync<EchoCallerRequest, string?>(
                    new EchoCallerRequest("x") { Principal = new ClaimsPrincipal(new ClaimsIdentity()) }, ct);
                await DeliverAsync(broker, anonCall, ct);
                await broker.ReplyAsync(ct);
                Assert.Equal("anon", await anonCall);

                // 3. Authenticated identity -> verified name & role preserved.
                var authCall = dispatcher.SendAsync<EchoCallerRequest, string?>(
                    new EchoCallerRequest("x") { Principal = authPrincipal }, ct);
                await DeliverAsync(broker, authCall, ct);
                await broker.ReplyAsync(ct);
                Assert.Equal("auth:alice:operator", await authCall);
                return;
            }

            if (scenario == "domain-failures") {
                // 4. Validation short-circuit in advisor -> reconstructed ValidationException with field violations & 1 Ack.
                mode = "validate-fail";
                var ackCountBefore = broker.Acknowledgements.Count;
                var valCall = dispatcher.SendAsync<EchoCallerRequest, string?>(new EchoCallerRequest("bad"), ct);
                await DeliverAsync(broker, valCall, ct);
                await broker.ReplyAsync(ct);
                var valErr = await Assert.ThrowsAsync<ValidationException>(() => valCall);
                Assert.Equal(422, valErr.Code);
                var badReq = Assert.Single(valErr.Details!, d => d is BadRequestDetail) as BadRequestDetail;
                Assert.Equal("tag", Assert.Single(badReq!.FieldViolations!).Field);
                Assert.Equal(ackCountBefore + 1, broker.Acknowledgements.Count);
                Assert.Equal(0, execCount);

                var acksBeforePreconditions = broker.Acknowledgements.Count;
                var nacksBeforePreconditions = broker.Rejections.Count;
                mode = "transition";
                var transition = dispatcher.SendAsync<EchoCallerRequest, string?>(new EchoCallerRequest("x"), ct);
                await DeliverAsync(broker, transition, ct);
                await broker.ReplyAsync(ct);
                var failure = await Assert.ThrowsAsync<FailedPreconditionException>(() => transition);
                Assert.Equal(400, failure.Code);
                Assert.Equal("FAILED_PRECONDITION", failure.Status);
                var info = Assert.IsType<ErrorInfoDetail>(Assert.Single(failure.Details!, d => d is ErrorInfoDetail));
                Assert.Equal("ALREADY_PUBLISHED", info.Reason);
                Assert.Equal("PUBLISHED", info.Metadata!["state"]);

                mode = "precondition";
                var precondition = dispatcher.SendAsync<EchoCallerRequest, string?>(new EchoCallerRequest("x"), ct);
                await DeliverAsync(broker, precondition, ct);
                await broker.ReplyAsync(ct);
                var normalFailure = await Assert.ThrowsAsync<FailedPreconditionException>(() => precondition);
                Assert.Equal(412, normalFailure.Code);
                Assert.Equal("FAILED_PRECONDITION", normalFailure.Status);
                Assert.Equal(acksBeforePreconditions + 2, broker.Acknowledgements.Count);
                Assert.Equal(nacksBeforePreconditions, broker.Rejections.Count);

                // 5. Authorization denial -> reconstructed PermissionDeniedException without raw secret text.
                mode = "deny";
                var denyCall = dispatcher.SendAsync<EchoCallerRequest, string?>(new EchoCallerRequest("x"), ct);
                await DeliverAsync(broker, denyCall, ct);
                await broker.ReplyAsync(ct);
                var denyErr = await Assert.ThrowsAsync<PermissionDeniedException>(() => denyCall);
                Assert.Equal(403, denyErr.Code);

                // 6. Quota exceeded with representable RetryInfoDetail -> reconstructed intact.
                mode = "quota";
                var quotaCall = dispatcher.SendAsync<EchoCallerRequest, string?>(new EchoCallerRequest("x"), ct);
                await DeliverAsync(broker, quotaCall, ct);
                await broker.ReplyAsync(ct);
                var quotaErr = await Assert.ThrowsAsync<QuotaExceededException>(() => quotaCall);
                Assert.Equal(429, quotaErr.Code);
                var retryInfo = Assert.Single(quotaErr.Details!, d => d is RetryInfoDetail) as RetryInfoDetail;
                Assert.Equal(TimeSpan.FromSeconds(15), retryInfo!.RetryDelay);

                // 7. Unhandled internal exception -> RequestDispatchException(Unknown), secret message never leaks.
                mode = "internal";
                var internalCall = dispatcher.SendAsync<EchoCallerRequest, string?>(new EchoCallerRequest("x"), ct);
                await DeliverAsync(broker, internalCall, ct);
                await broker.ReplyAsync(ct);
                var intErr = await Assert.ThrowsAsync<RequestDispatchException>(() => internalCall);
                Assert.Equal(DispatchOutcome.Unknown, intErr.Outcome);
                Assert.DoesNotContain("db-secret", intErr.Message, StringComparison.OrdinalIgnoreCase);

                // 8. Worker cancellation -> remote error (RequestDispatchException(Unknown)), NOT local OperationCanceledException.
                mode = "worker-cancel";
                var cancelCall = dispatcher.SendAsync<EchoCallerRequest, string?>(new EchoCallerRequest("x"), ct);
                await DeliverAsync(broker, cancelCall, ct);
                await broker.ReplyAsync(ct);
                var cancelErr = await Assert.ThrowsAsync<RequestDispatchException>(() => cancelCall);
                Assert.Equal(DispatchOutcome.Unknown, cancelErr.Outcome);
                return;
            }

            if (scenario == "disposal") {
                // 9. Scope disposal failure AFTER business success -> Unknown (not reported as non-execution!).
                mode           = "ok";
                throwOnDispose = true;
                var acksBeforeDisposal = broker.Acknowledgements.Count;
                var nacksBeforeDisposal = broker.Rejections.Count;
                var dispAfterSuccess = dispatcher.SendAsync<EchoCallerRequest, string?>(new EchoCallerRequest("x") { Principal = authPrincipal }, ct);
                await DeliverAsync(broker, dispAfterSuccess, ct);
                await broker.ReplyAsync(ct);
                var dispErr = await Assert.ThrowsAsync<RequestDispatchException>(() => dispAfterSuccess);
                Assert.Equal(DispatchOutcome.Unknown, dispErr.Outcome);
                Assert.Equal(acksBeforeDisposal, broker.Acknowledgements.Count);
                Assert.Equal(nacksBeforeDisposal + 1, broker.Rejections.Count);

                // 10. Simultaneous business domain failure + disposal failure -> Unknown (not clean domain failure!).
                mode           = "deny";
                throwOnDispose = true;
                var combinedCall = dispatcher.SendAsync<EchoCallerRequest, string?>(new EchoCallerRequest("x"), ct);
                await DeliverAsync(broker, combinedCall, ct);
                await broker.ReplyAsync(ct);
                var combinedErr = await Assert.ThrowsAsync<RequestDispatchException>(() => combinedCall);
                Assert.Equal(DispatchOutcome.Unknown, combinedErr.Outcome);
                Assert.Equal(acksBeforeDisposal, broker.Acknowledgements.Count);
                Assert.Equal(nacksBeforeDisposal + 2, broker.Rejections.Count);
                throwOnDispose = false;
                Assert.Equal(2, execCount);
                return;
            }

            mode = "ok";
            foreach (var blockConfirmation in new[] { false, true }) {
                var countBeforeLost = execCount;
                var reqsBeforeLost  = broker.Requests.Count;
                var acksBeforeLost  = broker.Acknowledgements.Count;
                var nacksBeforeLost = broker.Rejections.Count;
                var confirmation = blockConfirmation ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
                broker.RequestConfirmation = confirmation?.Task;
                try {
                    var lostCall = dispatcher.SendAsync<EchoCallerRequest, string?>(new EchoCallerRequest("lost") { Principal = authPrincipal }, ct);
                    await DeliverAsync(broker, lostCall, ct);
                    await broker.DropNextReplyAsync(ct);
                    var lostTag = broker.Requests[reqsBeforeLost].DeliveryTag;
                    Assert.Equal(lostTag, await broker.WaitForAckAsync(lostTag, TestDeadline, ct));
                    Assert.False(lostCall.IsCompleted);

                    clock.Advance(TimeSpan.FromSeconds(5));
                    var lostErr = await Assert.ThrowsAsync<RequestDispatchException>(() => lostCall.WaitAsync(ct));
                    Assert.Equal(DispatchOutcome.Unknown, lostErr.Outcome);
                    Assert.Equal(reqsBeforeLost + 1, broker.Requests.Count);
                    Assert.Equal(countBeforeLost + 1, execCount);
                    Assert.Equal(acksBeforeLost + 1, broker.Acknowledgements.Count);
                    Assert.Equal(nacksBeforeLost, broker.Rejections.Count);
                } finally {
                    confirmation?.SetResult();
                }
            }
        });
    }

    [Fact]
    public async Task Domain_Codecs_Use_The_First_Matching_Registration_On_Both_Hosts() {
        using var broker = new BrokerPair();
        var clientServices = new ServiceCollection();
        broker.ConfigureClient(clientServices);
        clientServices.AddRequestContract<ProbeRequest, string>("probe.v1.get");
        clientServices.AddSingleton<IRequestFailureCodec>(new RejectionCodec("different-domain", "unused"));
        clientServices.AddSingleton<IRequestFailureCodec>(new RejectionCodec("inventory", "client-first"));
        clientServices.AddSingleton<IRequestFailureCodec>(new RejectionCodec("inventory", "client-last"));

        var workerServices = new ServiceCollection();
        broker.ConfigureWorker(workerServices);
        workerServices.AddRequestContract<ProbeRequest, string>("probe.v1.get");
        workerServices.AddSingleton<IRequestFailureCodec>(new RejectionCodec("inventory", "worker-first"));
        workerServices.AddSingleton<IRequestFailureCodec>(new RejectionCodec("different-domain", "worker-last"));
        workerServices.AddScoped<IRequestHandler<ProbeRequest, string>, RejectionHandler>();

        await using var client = clientServices.BuildServiceProvider();
        await using var worker = workerServices.BuildServiceProvider();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await broker.RunWorkerAsync(worker, TestDeadline, guard.Token, async ct => {
            await using var scope = client.CreateAsyncScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            var pending = dispatcher.SendAsync<ProbeRequest, string>(new(), ct);
            await DeliverAsync(broker, pending, ct);
            await broker.ReplyAsync(ct);

            var rejection = await Assert.ThrowsAsync<InventoryRejectedException>(() => pending);
            Assert.Equal("worker-first:client-first", rejection.Reason);
            Assert.Single(broker.Acknowledgements);
            Assert.Empty(broker.Rejections);
        });
    }

    [Fact]
    public async Task Reject_Requests_Outside_ConsumerContracts_Subset_And_Handle_Broker_Redelivery() {
        using var broker = new BrokerPair();
        using var guard = new CancellationTokenSource(TestDeadline);
        var executions   = 0;

        var clientServices = new ServiceCollection();
        broker.ConfigureClient(clientServices);
        clientServices.AddRequestContract<ProbeRequest, string>("probe.v1.allowed");
        clientServices.AddRequestContract<OtherRequest, string>("probe.v1.other");

        var workerServices = new ServiceCollection();
        broker.ConfigureWorker(workerServices, o => o.ConsumerContracts.Add("probe.v1.allowed"));
        workerServices.AddRequestContract<ProbeRequest, string>("probe.v1.allowed");
        workerServices.AddRequestContract<OtherRequest, string>("probe.v1.other");
        workerServices.AddScoped<IRequestHandler<ProbeRequest, string>>(_ => new CountingProbeHandler(() => Interlocked.Increment(ref executions)));
        workerServices.AddScoped<IRequestHandler<OtherRequest, string>>(_ => new OtherHandler());

        await using var clientRoot = clientServices.BuildServiceProvider();
        await using var workerRoot = workerServices.BuildServiceProvider();

        await broker.RunWorkerAsync(workerRoot, TestDeadline, guard.Token, async ct => {
            Assert.Equal(["probe.v1.allowed"], broker.Bindings);

            await using var scope = clientRoot.CreateAsyncScope();
            var dispatcher        = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

            // Unbound contract hits mandatory return -> DispatchOutcome.NotSent.
            var unboundErr = await Assert.ThrowsAsync<RequestDispatchException>(() =>
                dispatcher.SendAsync<OtherRequest, string>(new(), ct));
            Assert.Equal(DispatchOutcome.NotSent, unboundErr.Outcome);

            // Valid bound request + simulated broker redelivery.
            var call = dispatcher.SendAsync<ProbeRequest, string>(new(), ct);
            await DeliverAsync(broker, call, ct);
            var redeliveryTag = await broker.RedeliverLastRequestAsync(ct);
            await broker.ReplyAsync(ct);

            Assert.Equal("count:1", await call);
            var tag = broker.Requests[^1].DeliveryTag;
            Assert.NotEqual(tag, redeliveryTag);
            Assert.Equal([tag, redeliveryTag], broker.Acknowledgements);
            Assert.Equal(2, executions);
        });
    }





    private static async Task DeliverAsync(BrokerPair broker, Task request, CancellationToken ct) {
        var delivery = broker.DeliverAsync(ct);
        if (await Task.WhenAny(delivery, request).WaitAsync(ct) == request) {
            await request;
            throw new InvalidOperationException("Dispatch completed before delivery of its captured request.");
        }

        await delivery;
    }





    private sealed class InventoryRejectedException(string reason) : SchemataException(409, "ABORTED")
    {
        public string Reason { get; } = reason;
    }

    private sealed class RejectionHandler : IRequestHandler<ProbeRequest, string>
    {
        public Task<string> HandleAsync(ProbeRequest request, AdviceContext context, CancellationToken ct = default) =>
            throw new InventoryRejectedException("ITEM_UNAVAILABLE");
    }

    private sealed class RejectionCodec(string tag, string label) : IRequestFailureCodec
    {
        public RequestFailure? Encode(Exception error) => error is InventoryRejectedException rejected
            ? new(RequestFailureKinds.Domain, rejected.Code, rejected.Status, JsonSerializer.SerializeToElement(new { tag, label }))
            : null;

        public Exception? Decode(RequestFailure failure) =>
            failure.Kind == RequestFailureKinds.Domain
             && failure.Details.TryGetProperty("tag", out var remoteTag)
             && remoteTag.GetString() == tag
                ? new InventoryRejectedException($"{failure.Details.GetProperty("label").GetString()}:{label}")
                : null;
    }



    private sealed record ProbeRequest : IQuery<string>;
    private sealed record OtherRequest : IQuery<string>;

    private sealed class NullableClassRequest : IRequest<NullableClassReply>, IRequestPrincipal
    {
        public string? Optional { get; init; } = "request-default";
        public required string? Required { get; init; }
        public ClaimsPrincipal? Principal { get; set; } = new(new ClaimsIdentity("constructor"));
    }

    private struct NullableStructRequest() : IRequest<NullableStructReply>, IRequestPrincipal
    {
        public string? Optional { get; init; } = "request-default";
        public required string? Required { get; init; }
        public ClaimsPrincipal? Principal { get; set; } = new(new ClaimsIdentity("constructor"));
    }

    private sealed class NullableClassReply
    {
        public string? Optional { get; init; } = "reply-default";
        public required string? Required { get; init; }
        public required string Caller { get; init; }
    }

    private readonly struct NullableStructReply()
    {
        public string? Optional { get; init; } = "reply-default";
        public required string? Required { get; init; }
        public required string Caller { get; init; }
    }

    private sealed class NullableEchoHandler :
        IRequestHandler<NullableClassRequest, NullableClassReply>,
        IRequestHandler<NullableStructRequest, NullableStructReply>
    {
        public Task<NullableClassReply> HandleAsync(NullableClassRequest request, AdviceContext context, CancellationToken ct) =>
            Task.FromResult(new NullableClassReply {
                Optional = request.Optional, Required = request.Required, Caller = Describe(request.Principal),
            });

        public Task<NullableStructReply> HandleAsync(NullableStructRequest request, AdviceContext context, CancellationToken ct) =>
            Task.FromResult(new NullableStructReply {
                Optional = request.Optional, Required = request.Required, Caller = Describe(request.Principal),
            });

        private static string Describe(ClaimsPrincipal? principal) => principal switch {
            null => "missing",
            { Identity.IsAuthenticated: true } => principal.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "missing-subject",
            _ => "anonymous",
        };
    }

    private sealed record EchoCallerRequest(string Tag) : ICommand<string?>, IRequestPrincipal
    {
        public ClaimsPrincipal? Principal { get; set; }
    }

    private sealed class ScopedContextState
    {
        public string Value { get; set; } = "unset";
    }

    private sealed class ScopePropagator : IMessageContextPropagator
    {
        public void Capture(IDictionary<string, string?> items, IServiceProvider source) =>
            items["scope"] = source.GetRequiredService<ScopedContextState>().Value;

        public ValueTask RestoreAsync(IReadOnlyDictionary<string, string?> items, IServiceProvider target, CancellationToken ct = default) =>
            ValueTask.CompletedTask;
    }

    private sealed class WorkerScopePropagator(List<string> trail) : IMessageContextPropagator
    {
        public void Capture(IDictionary<string, string?> items, IServiceProvider source) =>
            items["scope"] = source.GetRequiredService<ScopedContextState>().Value;

        public ValueTask RestoreAsync(IReadOnlyDictionary<string, string?> items, IServiceProvider target, CancellationToken ct = default) {
            target.GetRequiredService<ScopedContextState>().Value = items.GetValueOrDefault("scope") ?? "missing";
            trail.Add("restore");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingDisposable(List<string> trail) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() {
            trail.Add("dispose");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ConditionalDisposable(Func<bool> shouldThrow) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() {
            if (shouldThrow()) {
                throw new InvalidOperationException("scope-disposal-failed");
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class ValidationTrailAdvisor(List<string> trail) : IRequestPipelineAdvisor<ProbeRequest, string>
    {
        public int Order => 0;

        public Task<string> AdviseAsync(AdviceContext ctx, ProbeRequest request, RequestHandlerContinuation<string> next, CancellationToken ct = default) {
            trail.Add("validate");
            return next(ct);
        }
    }

    private sealed class WorkerProbeHandler(ScopedContextState state, RecordingDisposable disposable, List<string> trail, IEventBus bus)
        : IRequestHandler<ProbeRequest, string>
    {
        public async Task<string> HandleAsync(ProbeRequest request, AdviceContext context, CancellationToken ct = default) {
            _ = disposable;
            trail.Add("handle");
            await bus.PublishAsync(new ProbeObserved(), ct);
            return state.Value;
        }
    }

    private sealed record ProbeObserved : IEvent;

    private sealed class WorkerEventHandler(List<string> trail) : IEventHandler<ProbeObserved>
    {
        public Task HandleAsync(ProbeObserved @event, IReadOnlyList<EventSubscriptionMatch> matches,
            AdviceContext advice, CancellationToken ct = default) {
            trail.Add($"event:{advice.ServiceProvider.GetRequiredService<ScopedContextState>().Value}");
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingClientHandler : IRequestHandler<ProbeRequest, string>
    {
        public Task<string> HandleAsync(ProbeRequest request, AdviceContext context, CancellationToken ct = default) =>
            throw new InvalidOperationException("Client local handler must never run.");
    }

    private sealed class ShortCircuitAdvisor(Func<string> getMode) : IRequestPipelineAdvisor<EchoCallerRequest, string?>
    {
        public int Order => 0;

        public Task<string?> AdviseAsync(AdviceContext ctx, EchoCallerRequest request, RequestHandlerContinuation<string?> next, CancellationToken ct = default) {
            if (getMode() == "validate-fail") {
                throw new ValidationException([new ErrorFieldViolation { Field = "tag", Reason = "INVALID", Description = "bad tag" }]);
            }

            return next(ct);
        }
    }

    private sealed class EchoCallerHandler(ConditionalDisposable disposable, Func<string> getMode, Func<int> increment) : IRequestHandler<EchoCallerRequest, string?>
    {
        public Task<string?> HandleAsync(EchoCallerRequest request, AdviceContext context, CancellationToken ct = default) {
            _ = disposable;
            increment();
            return getMode() switch {
                "deny"          => throw new PermissionDeniedException(),
                "transition"    => throw FailedPreconditionException.InvalidTransition("ALREADY_PUBLISHED",
                    new Dictionary<string, string?> { ["state"] = "PUBLISHED" }),
                "precondition"  => throw new FailedPreconditionException(),
                "quota"         => ThrowQuota(),
                "internal"      => throw new InvalidOperationException("db-secret-password-leak"),
                "worker-cancel" => throw new OperationCanceledException("worker stopped"),
                _               => Task.FromResult(FormatPrincipal(request.Principal)),
            };
        }

        private static Task<string?> ThrowQuota() {
            var ex = new QuotaExceededException();
            ex.Details!.Add(new RetryInfoDetail { RetryDelay = TimeSpan.FromSeconds(15) });
            throw ex;
        }

        private static string? FormatPrincipal(ClaimsPrincipal? principal) {
            if (principal is null) {
                return null;
            }

            if (principal.Identity is not { IsAuthenticated: true }) {
                return "anon";
            }

            var role = principal.IsInRole("operator") ? "operator" : "none";
            return $"auth:{principal.Identity.Name}:{role}";
        }
    }

    private sealed class CountingProbeHandler(Func<int> increment) : IRequestHandler<ProbeRequest, string>
    {
        public Task<string> HandleAsync(ProbeRequest request, AdviceContext context, CancellationToken ct = default) =>
            Task.FromResult($"count:{increment()}");
    }

    private sealed class OtherHandler : IRequestHandler<OtherRequest, string>
    {
        public Task<string> HandleAsync(OtherRequest request, AdviceContext context, CancellationToken ct = default) =>
            Task.FromResult("other");
    }
}
