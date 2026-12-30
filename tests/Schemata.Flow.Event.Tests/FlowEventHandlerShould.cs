using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Event.Skeleton;
using Schemata.Flow.Event.Handlers;
using Schemata.Flow.Foundation;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton;
using Xunit;

namespace Schemata.Flow.Event.Tests;

public sealed class FlowEventHandlerShould
{
    [Fact]
    public async Task Group_Matched_Subscriptions_By_Target_Token_And_Event_With_Deduplicated_Elements() {
        var sent = new List<DeliverMatchedCatchRequest>();
        var executor = new Mock<IRequestExecutor>(MockBehavior.Strict);
        executor.Setup(value => value.StartAsync<DeliverMatchedCatchRequest, SignalDeliveryResult>(
                    It.IsAny<DeliverMatchedCatchRequest>(), It.IsAny<IServiceProvider>(), It.IsAny<CancellationToken>()))
                .Callback<DeliverMatchedCatchRequest, IServiceProvider, CancellationToken>((request, _, _) => sent.Add(request))
                .ReturnsAsync((DeliverMatchedCatchRequest request, IServiceProvider _, CancellationToken _) =>
                    new SignalDeliveryResult(request.ProcessCanonicalName, SignalDeliveryStatus.Delivered));

        using var restored = new ServiceCollection().AddSingleton(executor.Object).BuildServiceProvider();
        var runner = new Mock<IMessageExecutionScopeRunner>(MockBehavior.Strict);
        runner.Setup(value => value.RunAsync(It.IsAny<MessageContext?>(),
                    It.IsAny<Func<IServiceProvider, CancellationToken, ValueTask<Unit>>>(), It.IsAny<CancellationToken>()))
              .Returns((MessageContext? _, Func<IServiceProvider, CancellationToken, ValueTask<Unit>> work, CancellationToken ct) =>
                  work(restored, ct));
        using var incoming = new ServiceCollection().AddSingleton(runner.Object).BuildServiceProvider();

        IReadOnlyList<EventSubscriptionMatch> matches =
            [
                new("other:1", "foreign", "sig", "processes/p1", null, "ignored"),
                new("flow:processes/p1:catch-a:broadcast", FlowConstants.EventSubscriptions.Kind, "sig", "processes/p1", null, "catch-a"),
                new("flow:processes/p1:catch-b:broadcast", FlowConstants.EventSubscriptions.Kind, "sig", "processes/p1", null, "catch-b"),
                new("flow:processes/p1:catch-a:dup", FlowConstants.EventSubscriptions.Kind, "sig", "processes/p1", null, "catch-a"),
                new("flow:processes/p1:catch-m:t1", FlowConstants.EventSubscriptions.Kind, "msg", "processes/p1", "processes/p1/tokens/t1", "catch-m"),
                new("flow:processes/p2:catch-a:broadcast", FlowConstants.EventSubscriptions.Kind, "sig", "processes/p2", null, "catch-a"),
                new("flow:processes/p1:catch-c:t1", FlowConstants.EventSubscriptions.Kind, "sig", "processes/p1", "processes/p1/tokens/t1", "catch-c"),
            ];

        var payload = new Notice();
        await new FlowEventHandler().HandleAsync(payload, matches, new AdviceContext(incoming), CancellationToken.None);

        Assert.Equal(4, sent.Count);

        var p1Signal = sent[0];
        Assert.Equal("processes/p1", p1Signal.ProcessCanonicalName);
        Assert.Equal("sig", p1Signal.EventName);
        Assert.Null(p1Signal.Token);
        Assert.Same(payload, p1Signal.Payload);
        Assert.Equal(["catch-a", "catch-b"], p1Signal.Elements.OrderBy(e => e));

        var p1Message = sent[1];
        Assert.Equal("processes/p1", p1Message.ProcessCanonicalName);
        Assert.Equal("msg", p1Message.EventName);
        Assert.Equal("processes/p1/tokens/t1", p1Message.Token);
        Assert.Same(payload, p1Message.Payload);
        Assert.Equal(["catch-m"], p1Message.Elements.OrderBy(e => e));

        var p2Signal = sent[2];
        Assert.Equal("processes/p2", p2Signal.ProcessCanonicalName);
        Assert.Equal("sig", p2Signal.EventName);
        Assert.Null(p2Signal.Token);
        Assert.Same(payload, p2Signal.Payload);
        Assert.Equal(["catch-a"], p2Signal.Elements.OrderBy(e => e));

        var addressedSignal = sent[3];
        Assert.Equal(("processes/p1", "sig", "processes/p1/tokens/t1"),
            (addressedSignal.ProcessCanonicalName, addressedSignal.EventName, addressedSignal.Token));
        Assert.Same(payload, addressedSignal.Payload);
        Assert.Equal("catch-c", Assert.Single(addressedSignal.Elements));
    }

    [Theory]
    [InlineData(SignalDeliveryStatus.Delivered)]
    [InlineData(SignalDeliveryStatus.Canceled)]
    [InlineData(SignalDeliveryStatus.NoLongerWaiting)]
    [InlineData(SignalDeliveryStatus.ConditionNotMet)]
    [InlineData(SignalDeliveryStatus.Failed)]
    public async Task Await_And_Propagate_The_Matched_Command_Outcome(SignalDeliveryStatus status) {
        const string process = "processes/p1";
        var payload = new Notice();
        var failure = new InvalidOperationException("matched catch failed");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<SignalDeliveryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new Mock<IRequestExecutor>(MockBehavior.Strict);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var restored = new ServiceCollection().AddSingleton(executor.Object).BuildServiceProvider();
        executor.Setup(value => value.StartAsync<DeliverMatchedCatchRequest, SignalDeliveryResult>(
                    It.Is<DeliverMatchedCatchRequest>(request => request.ProcessCanonicalName == process && request.Payload == payload
                        && request.EventName == "sig" && request.Elements.Contains("catch")), restored, timeout.Token))
                .Returns(() => { entered.SetResult(); return result.Task; });
        var runner = new Mock<IMessageExecutionScopeRunner>(MockBehavior.Strict);
        runner.Setup(value => value.RunAsync(It.IsAny<MessageContext?>(),
                    It.IsAny<Func<IServiceProvider, CancellationToken, ValueTask<Unit>>>(), timeout.Token))
              .Returns((MessageContext? _, Func<IServiceProvider, CancellationToken, ValueTask<Unit>> work, CancellationToken ct) =>
                  work(restored, ct));
        using var incoming = new ServiceCollection().AddSingleton(runner.Object).BuildServiceProvider();
        IReadOnlyList<EventSubscriptionMatch> matches = [new("sub", FlowConstants.EventSubscriptions.Kind, "sig", process, null, "catch")];
        var delivery = new FlowEventHandler().HandleAsync(payload, matches, new AdviceContext(incoming), timeout.Token);
        try {
            await entered.Task.WaitAsync(timeout.Token);
            Assert.False(delivery.IsCompleted);
        } finally {
            result.TrySetResult(new SignalDeliveryResult(process, status, status == SignalDeliveryStatus.Failed ? failure : null));
            if (status == SignalDeliveryStatus.Canceled) {
                var canceled = await Assert.ThrowsAsync<OperationCanceledException>(() => delivery.WaitAsync(timeout.Token));
                Assert.Equal(timeout.Token, canceled.CancellationToken);
            } else if (status == SignalDeliveryStatus.Failed) {
                Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => delivery.WaitAsync(timeout.Token)));
            } else {
                await delivery.WaitAsync(timeout.Token);
            }
        }
        executor.VerifyAll();
        executor.VerifyNoOtherCalls();
    }

    private sealed class Notice : IEvent;
}
