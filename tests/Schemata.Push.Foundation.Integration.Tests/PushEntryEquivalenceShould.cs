using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch.Advisors;
using Schemata.Entity.Repository;
using Schemata.Push.Foundation;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Commands;
using Schemata.Push.Skeleton.Entities;
using Xunit;
using static Schemata.Push.Foundation.Integration.Tests.Fixtures.PushSchedulingFixture;

namespace Schemata.Push.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class PushEntryEquivalenceShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Send_Facade_Forwards_Notification_Through_Dispatcher_And_Isolates_Target_Failure(bool fixedTarget) {
        var captured       = new TaskCompletionSource<SendPushRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pushAdvisor    = new CapturingPushAdvisor(captured);
        var commandAdvisor = new MarkerCommandAdvisor();
        await using var host = await SqliteScheduleHarness.CreateAsync(DateTimeOffset.UnixEpoch, services => {
            services.AddSingleton<IRequestPipelineAdvisor<SendPushRequest, PushResult>>(commandAdvisor);
            services.AddSingleton<IRequestPipelineAdvisor<SendPushRequest, PushResult>>(pushAdvisor);
            services.AddKeyedSingleton<IPushTransport>("sent", new ImmediateTransport());
            services.AddKeyedSingleton<IPushTransport>("failed", new ThrowingTransport());
        });
        var epA = await EnrollAsync(host.Services, "users/one", "sent", "a");
        var epB = await EnrollAsync(host.Services, "users/one", "failed", "b");
        var target = fixedTarget
            ? (PushTarget)new FixedTarget([new(epA.Reference, epA.Version), new(epB.Reference, epB.Version)], "orders.paid")
            : new RecipientTarget("users/one");
        await using var scope = host.Services.CreateAsyncScope();

        var content = PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "message"u8);
        var result = await scope.ServiceProvider.GetRequiredService<IPushService>()
            .SendAsync(new PushNotification("notif-1", content, target, PushOptions.Default));

        var request = await captured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("message"u8.ToArray(), request.Notification.Content.Bytes.ToArray());
        if (fixedTarget) Assert.Equal("orders.paid", Assert.IsType<FixedTarget>(request.Notification.Target).Topic);
        else Assert.Equal("users/one", Assert.IsType<RecipientTarget>(request.Notification.Target).Subject);
        Assert.Same(commandAdvisor.Context, pushAdvisor.Context);

        var executed = Assert.IsType<PushExecuted>(result);
        Assert.Equal(PushSummary.Unknown, executed.Report.Summary);
        Assert.Equal(2, executed.Report.Outcomes.Length);
        Assert.Equal(TransportStatus.Accepted, Assert.Single(executed.Report.Outcomes, outcome => outcome.Endpoint == epA).Result.Status);
        Assert.Equal(TransportStatus.Unknown, Assert.Single(executed.Report.Outcomes, outcome => outcome.Endpoint == epB).Result.Status);
        Assert.Equal([epA, epB], executed.Report.Outcomes.Select(outcome => outcome.Endpoint));
    }

    [Fact]
    public async Task Caller_Cancellation_Propagates_And_Preserves_Completed_Transport_Results() {
        using var cancellation = new CancellationTokenSource();
        var epA = new PushEndpoint("partner", "devices/a", Guid.NewGuid());
        var epB = new PushEndpoint("partner", "devices/b", Guid.NewGuid());
        var epC = new PushEndpoint("partner", "devices/c", Guid.NewGuid());
        var calls = new List<string>();

        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), cancellation.Token))
                 .Returns((PushAttempt attempt, CancellationToken ct) => {
                     calls.Add(attempt.Delivery.Endpoint.Reference);
                     return attempt.Delivery.Endpoint.Reference switch {
                         "devices/a" => ValueTask.FromResult(new TransportResult(TransportStatus.Accepted, Receipt: "rcpt-a")),
                         "devices/b" => Cancel(),
                         _           => throw new InvalidOperationException("Unstarted target C should never run after cancellation."),
                     };

                     ValueTask<TransportResult> Cancel() {
                         cancellation.Cancel();
                         return ValueTask.FromCanceled<TransportResult>(ct);
                     }
                 });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKeyedSingleton<IPushTransport>("partner", transport.Object);
        services.AddKeyedSingleton<IPushTargetResolver>(("partner", "devices"), new StaticTargets([epA, epB, epC]));
        services.AddSchemataPush();
        await using var root  = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();

        var error = await Assert.ThrowsAsync<PushExecutionCanceledException>(() => push.SendAsync(new PushNotification(
            "notif-cancel",
            PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "notice"u8),
            new CustomTarget("devices", new Dictionary<string, string?>()),
            PushOptions.Default), cancellation.Token).AsTask());

        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(["devices/a", "devices/b"], calls);
        Assert.Equal(PushSummary.AllAccepted, error.PartialReport.Summary);
        var only = Assert.Single(error.PartialReport.Outcomes);
        Assert.Equal(epA, only.Endpoint);
        Assert.Equal(TransportStatus.Accepted, only.Result.Status);
        Assert.Equal("rcpt-a", only.Result.Receipt);
        Assert.Null(only.Retry);
    }

    [Fact]
    public async Task Independent_Target_Timeout_Is_Unknown_And_Subsequent_Target_Still_Runs() {
        var epA = new PushEndpoint("partner", "devices/a", Guid.NewGuid());
        var epB = new PushEndpoint("partner", "devices/b", Guid.NewGuid());
        var epC = new PushEndpoint("partner", "devices/c", Guid.NewGuid());

        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                 .Returns((PushAttempt attempt, CancellationToken _) => attempt.Delivery.Endpoint.Reference switch {
                     "devices/a" => ValueTask.FromResult(new TransportResult(TransportStatus.Accepted, Receipt: "rcpt-a")),
                     "devices/b" => ValueTask.FromException<TransportResult>(new TaskCanceledException("endpoint timeout")),
                     _           => ValueTask.FromResult(new TransportResult(TransportStatus.Accepted, Receipt: "rcpt-c")),
                 });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKeyedSingleton<IPushTransport>("partner", transport.Object);
        services.AddKeyedSingleton<IPushTargetResolver>(("partner", "devices"), new StaticTargets([epA, epB, epC]));
        services.AddSchemataPush();
        await using var root  = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();

        var executed = Assert.IsType<PushExecuted>(await push.SendAsync(new PushNotification(
            "notif-timeout",
            PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "notice"u8),
            new CustomTarget("devices", new Dictionary<string, string?>()),
            PushOptions.Default)));

        Assert.Equal(PushSummary.Unknown, executed.Report.Summary);
        Assert.Collection(executed.Report.Outcomes,
            a => Assert.Equal(("devices/a", TransportStatus.Accepted), (a.Endpoint.Reference, a.Result.Status)),
            b => Assert.Equal(("devices/b", TransportStatus.Unknown), (b.Endpoint.Reference, b.Result.Status)),
            c => Assert.Equal(("devices/c", TransportStatus.Accepted), (c.Endpoint.Reference, c.Result.Status)));
    }

    [Fact]
    public async Task GetForOwner_Facade_Materializes_Repository_Before_First_Yield() {
        var stream = new TrackingAsyncEnumerable([
            Subscription("one"),
            Subscription("two"),
            Subscription("three"),
        ]);
        var repository = new Mock<IRepository<SchemataPushSubscription>>();
        repository.Setup(value => value.ListAsync<SchemataPushSubscription>(
                             It.IsAny<Func<IQueryable<SchemataPushSubscription>, IQueryable<SchemataPushSubscription>>>(),
                             It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(stream);
        var services = new ServiceCollection();
        services.AddSingleton(repository.Object);
        services.AddSchemataPush();
        using var provider = services.BuildServiceProvider();
        await using var enumerator = provider.GetRequiredService<IPushSubscriptionManager>()
                                             .GetForOwnerAsync("owners/one")
                                             .GetAsyncEnumerator();

        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(4, stream.MoveNextCalls);
    }

    private static SchemataPushSubscription Subscription(string key) =>
        new() { Owner = "owners/one", Provider = "email", ProviderKey = key };

    private sealed class MarkerCommandAdvisor : IRequestPipelineAdvisor<SendPushRequest, PushResult>
    {
        public AdviceContext? Context { get; private set; }
        public int Order => 0;

        public Task<PushResult> AdviseAsync(
            AdviceContext                        ctx,
            SendPushRequest                      request,
            RequestHandlerContinuation<PushResult> next,
            CancellationToken                    ct = default
        ) {
            Context = ctx;
            return next(ct);
        }
    }

    private sealed class CapturingPushAdvisor(TaskCompletionSource<SendPushRequest> capture)
        : IRequestPipelineAdvisor<SendPushRequest, PushResult>
    {
        public AdviceContext? Context { get; private set; }
        public int Order => 0;

        public Task<PushResult> AdviseAsync(
            AdviceContext                        ctx,
            SendPushRequest                      request,
            RequestHandlerContinuation<PushResult> next,
            CancellationToken                    ct = default
        ) {
            Context = ctx;
            capture.TrySetResult(request);
            return next(ct);
        }
    }

    private sealed class ImmediateTransport : IPushTransport
    {
        public ValueTask<TransportResult> TrySendAsync(PushAttempt attempt, CancellationToken ct) =>
            ValueTask.FromResult(new TransportResult(TransportStatus.Accepted));
    }

    private sealed class ThrowingTransport : IPushTransport
    {
        public ValueTask<TransportResult> TrySendAsync(PushAttempt attempt, CancellationToken ct) =>
            throw new InvalidOperationException("transport failed");
    }

    private sealed class StaticTargets(IReadOnlyList<PushEndpoint> endpoints) : IPushTargetResolver
    {
        public ValueTask<IReadOnlyList<PushEndpoint>> ResolveAsync(PushTarget target, CancellationToken ct = default) =>
            ValueTask.FromResult(endpoints);
        public ValueTask<TransportStatus?> CheckAsync(PushEndpoint endpoint, CancellationToken ct = default) =>
            ValueTask.FromResult<TransportStatus?>(null);
    }

    private sealed class TrackingAsyncEnumerable(IReadOnlyList<SchemataPushSubscription> rows)
        : IAsyncEnumerable<SchemataPushSubscription>, IAsyncEnumerator<SchemataPushSubscription>
    {
        private int _index = -1;
        public int MoveNextCalls { get; private set; }
        public SchemataPushSubscription Current => rows[_index];
        public IAsyncEnumerator<SchemataPushSubscription> GetAsyncEnumerator(CancellationToken ct = default) => this;
        public ValueTask<bool> MoveNextAsync() {
            MoveNextCalls++;
            return ValueTask.FromResult(++_index < rows.Count);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
