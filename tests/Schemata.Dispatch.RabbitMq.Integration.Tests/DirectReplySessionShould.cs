using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Dispatch.RabbitMq.Runtime;
using Schemata.Transport.RabbitMq;
using Xunit;

namespace Schemata.Dispatch.RabbitMq.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class DirectReplySessionShould
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 19, 13, 0, 0, TimeSpan.Zero);

    private sealed record ProbeRequest(string Scope) : IRequest<string>;

    private static readonly RequestContract ProbeContract = new RequestContract<ProbeRequest, string>("probe.v1.echo");

    private sealed class SessionHarness : IAsyncDisposable
    {
        private readonly ServiceProvider _dpHost;

        public SessionHarness(int maxInFlight = 32) {
            var services = new ServiceCollection();
            services.AddDataProtection()
                    .SetApplicationName("Schemata.Dispatch.DirectReplyTest")
                    .UseEphemeralDataProtectionProvider();
            _dpHost     = services.BuildServiceProvider();
            Clock       = new ControllableTime(BaseTime);
            Protection  = new RequestProtection(_dpHost.GetRequiredService<IDataProtectionProvider>(), "svc-direct", Clock);
            Connections = new Mock<IRabbitMqConnectionProvider>(MockBehavior.Strict);
            var options = Options.Create(new RabbitMqRequestOptions {
                ServiceName  = "svc-direct",
                ExchangeName = "schemata.requests",
                ExchangeType = "direct",
                MaxInFlight  = maxInFlight,
            });
            Session = new DirectReplySession(options, Connections.Object, Protection, Clock);
        }

        public ControllableTime                  Clock       { get; }
        public RequestProtection                 Protection  { get; }
        public Mock<IRabbitMqConnectionProvider> Connections { get; }
        public DirectReplySession                Session     { get; }

        public byte[] BuildProtectedReply(string contract, string id, DateTimeOffset deadline, string value) {
            var env = new ReplyEnvelope(contract, id, deadline, new ReplyValue(JsonSerializer.SerializeToElement(value)), null);
            return Protection.ProtectReply(env);
        }

        public async ValueTask DisposeAsync() {
            await Session.DisposeAsync();
            await _dpHost.DisposeAsync();
        }
    }

    private sealed record PublishedFrame(string RoutingKey, bool Mandatory, BasicProperties Properties, byte[] Body);

    private static (Mock<IConnection> Connection, Mock<IChannel> Channel, List<string> CallOrder, List<PublishedFrame> Published, Func<IAsyncBasicConsumer?> GetConsumer)
        CreateMockChannel(Func<PublishedFrame, int, CancellationToken, ValueTask>? onPublish = null) {
        var order     = new List<string>();
        var published = new List<PublishedFrame>();
        IAsyncBasicConsumer? capturedConsumer = null;
        var isOpen = true;

        var channel = new Mock<IChannel>();
        channel.SetupGet(c => c.IsOpen).Returns(() => isOpen);
        channel.Setup(c => c.ExchangeDeclareAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>()))
               .Callback(() => order.Add("exchange"))
               .Returns(Task.CompletedTask);
        channel.Setup(c => c.BasicConsumeAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(),
            It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
               .Callback<string, bool, string, bool, bool, IDictionary<string, object?>?, IAsyncBasicConsumer, CancellationToken>(
                   (queue, autoAck, _, _, _, _, consumer, _) => {
                       Assert.Equal("amq.rabbitmq.reply-to", queue);
                       Assert.True(autoAck);
                       capturedConsumer = consumer;
                       order.Add("consume");
                   })
               .ReturnsAsync("ctag-direct");
        channel.Setup(c => c.BasicPublishAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
               .Returns((string _, string rk, bool mandatory, BasicProperties props, ReadOnlyMemory<byte> body, CancellationToken ct) => {
                   order.Add("publish");
                   var frame = new PublishedFrame(rk, mandatory, props, body.ToArray());
                   published.Add(frame);
                   return onPublish is not null ? onPublish(frame, published.Count, ct) : ValueTask.CompletedTask;
               });
        channel.Setup(c => c.DisposeAsync())
               .Callback(() => {
                   isOpen = false;
                   order.Add("dispose");
               })
               .Returns(ValueTask.CompletedTask);

        var connection = new Mock<IConnection>();
        connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .Callback<CreateChannelOptions, CancellationToken>((opts, _) => {
                      Assert.True(opts.PublisherConfirmationsEnabled);
                      Assert.True(opts.PublisherConfirmationTrackingEnabled);
                  })
                  .ReturnsAsync(channel.Object);

        return (connection, channel, order, published, () => capturedConsumer);
    }

    private static Task DeliverReplyAsync(IAsyncBasicConsumer consumer, string correlationId, byte[] body) =>
        consumer.HandleBasicDeliverAsync(
            "ctag-direct", 1, false, string.Empty, "amq.rabbitmq.reply-to",
            new BasicProperties { CorrelationId = correlationId, ContentType = "application/octet-stream" },
            body, CancellationToken.None);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Trusted_Reply_Keeps_Publish_Cancellable_And_Occupies_Capacity(bool retire) {
        await using var h = new SessionHarness(maxInFlight: 1);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (connection, channel, _, published, getConsumer) = CreateMockChannel(async (_, count, token) => {
            if (count == 2) {
                secondPublished.TrySetResult();
                return;
            }

            entered.TrySetResult();
            try {
                await release.Task.WaitAsync(token);
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                cancelled.TrySetResult();
                await release.Task;
                throw;
            }
        });
        h.Connections.Setup(c => c.GetConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(connection.Object);
        var guard = TimeSpan.FromSeconds(5);
        var deadline = BaseTime.AddSeconds(30);
        var body = JsonSerializer.SerializeToElement(1);
        try {
            var pending = h.Session.ExchangeAsync(ProbeContract, body, null, null, deadline);
            await entered.Task.WaitAsync(guard);
            var id = Assert.Single(published).Properties.CorrelationId!;
            await DeliverReplyAsync(getConsumer()!, id, h.BuildProtectedReply(ProbeContract.Name, id, deadline, "won-first"));
            Assert.Equal("won-first", (await pending.WaitAsync(guard)).Body!.Value.GetString());
            var rejected = await Assert.ThrowsAsync<RequestDispatchException>(() =>
                h.Session.ExchangeAsync(ProbeContract, body, null, null, deadline).WaitAsync(guard));
            Assert.Equal(DispatchOutcome.NotSent, rejected.Outcome);

            Task? disposal = null;
            if (retire) {
                disposal = h.Session.DisposeAsync().AsTask();
            } else {
                h.Clock.Advance(TimeSpan.FromSeconds(30));
            }

            await cancelled.Task.WaitAsync(guard);
            if (disposal is not null) Assert.False(disposal.IsCompleted);
            channel.Verify(c => c.DisposeAsync(), Times.Never);
            Assert.Single(published);
            release.TrySetResult();

            if (disposal is not null) {
                await disposal.WaitAsync(guard);
                channel.Verify(c => c.DisposeAsync(), Times.Once);
                Assert.Single(published);
            } else {
                var nextDeadline = deadline.AddSeconds(30);
                using var retryBudget = new CancellationTokenSource(guard);
                Task<ReplyEnvelope> next;
                while (true) {
                    retryBudget.Token.ThrowIfCancellationRequested();
                    next = h.Session.ExchangeAsync(ProbeContract, body, null, null, nextDeadline, retryBudget.Token);
                    try {
                        await Task.WhenAny(next, secondPublished.Task).WaitAsync(retryBudget.Token);
                        if (secondPublished.Task.IsCompleted) break;
                        await next;
                    } catch (RequestDispatchException ex) when (ex.Outcome == DispatchOutcome.NotSent) {
                        await Task.Yield();
                    }
                }

                var nextId = published[1].Properties.CorrelationId!;
                await DeliverReplyAsync(getConsumer()!, nextId,
                    h.BuildProtectedReply(ProbeContract.Name, nextId, nextDeadline, "won-next"));
                Assert.Equal("won-next", (await next.WaitAsync(guard)).Body!.Value.GetString());
                Assert.Equal(2, published.Count);
            }
        } finally {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData("reply")]
    [InlineData("cancel")]
    [InlineData("deadline")]
    [InlineData("return")]
    public async Task First_Terminal_Event_Completes_Before_Publish_Exits_But_Keeps_Writer_And_Capacity(string winner) {
        await using var h = new SessionHarness(maxInFlight: 2);
        using var caller = new CancellationTokenSource();
        var entered = new TaskCompletionSource<PublishedFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextEntered = new TaskCompletionSource<PublishedFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (connection, channel, _, published, getConsumer) = CreateMockChannel(async (frame, count, _) => {
            if (count == 1) {
                entered.SetResult(frame);
                await release.Task;
                throw new PublishException(1, isReturn: false);
            }

            nextEntered.TrySetResult(frame);
        });
        h.Connections.Setup(c => c.GetConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(connection.Object);
        var guard = TimeSpan.FromSeconds(5);
        var deadline = BaseTime.AddSeconds(30);
        var body = JsonSerializer.SerializeToElement(1);

        try {
            var first = h.Session.ExchangeAsync(ProbeContract, body, null, null, deadline, caller.Token);
            var frame = await entered.Task.WaitAsync(guard);
            var id = frame.Properties.CorrelationId!;
            var consumer = getConsumer()!;
            var lateReply = h.BuildProtectedReply(ProbeContract.Name, id, deadline, "stale");

            switch (winner) {
                case "reply":
                    await DeliverReplyAsync(consumer, id, h.BuildProtectedReply(ProbeContract.Name, id, deadline, "first"));
                    Assert.Equal("first", (await first.WaitAsync(guard)).Body!.Value.GetString());
                    break;
                case "cancel":
                    caller.Cancel();
                    var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(guard));
                    Assert.Equal(caller.Token, cancelled.CancellationToken);
                    break;
                case "deadline":
                    h.Clock.Advance(TimeSpan.FromSeconds(30));
                    var expired = await Assert.ThrowsAsync<RequestDispatchException>(() => first.WaitAsync(guard));
                    Assert.Equal(DispatchOutcome.Unknown, expired.Outcome);
                    break;
                case "return":
                    channel.Raise(c => c.BasicReturnAsync += null!, channel.Object,
                        new BasicReturnEventArgs(312, "NO_ROUTE", "schemata.requests", frame.RoutingKey,
                            frame.Properties, frame.Body, CancellationToken.None));
                    var returned = await Assert.ThrowsAsync<RequestDispatchException>(() => first.WaitAsync(guard));
                    Assert.Equal(DispatchOutcome.NotSent, returned.Outcome);
                    break;
            }

            var nextDeadline = deadline.AddSeconds(30);
            var next = h.Session.ExchangeAsync(ProbeContract, body, null, null, nextDeadline);
            Assert.False(nextEntered.Task.IsCompleted);
            var full = await Assert.ThrowsAsync<RequestDispatchException>(() =>
                h.Session.ExchangeAsync(ProbeContract, body, null, null, nextDeadline).WaitAsync(guard));
            Assert.Equal(DispatchOutcome.NotSent, full.Outcome);

            release.SetResult();
            var nextId = (await nextEntered.Task.WaitAsync(guard)).Properties.CorrelationId!;
            Assert.NotEqual(id, nextId);
            await DeliverReplyAsync(consumer, id, lateReply);
            await DeliverReplyAsync(consumer, nextId, h.BuildProtectedReply(ProbeContract.Name, nextId, nextDeadline, "next"));
            Assert.Equal("next", (await next.WaitAsync(guard)).Body!.Value.GetString());
            Assert.Equal(2, published.Count);
        } finally {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData("dispose")]
    [InlineData("cancel")]
    [InlineData("deadline")]
    public async Task Stop_Cancels_Connection_Setup_Without_Publishing(string stop) {
        await using var h = new SessionHarness(maxInFlight: 1);
        using var caller = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var guard = TimeSpan.FromSeconds(5);
        var (connection, _, _, published, _) = CreateMockChannel();
        h.Connections.Setup(c => c.GetConnectionAsync(It.IsAny<CancellationToken>()))
         .Returns(async (CancellationToken token) => {
             entered.TrySetResult();
             using var registration = token.Register(() => cancelled.TrySetResult());
             await release.Task;
             token.ThrowIfCancellationRequested();
             return connection.Object;
         });

        try {
            var pending = h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(1),
                null, null, BaseTime.AddSeconds(30), caller.Token);
            await entered.Task.WaitAsync(guard);

            Task? disposal = null;
            if (stop == "dispose") disposal = h.Session.DisposeAsync().AsTask();
            else if (stop == "cancel") caller.Cancel();
            else h.Clock.Advance(TimeSpan.FromSeconds(30));

            await cancelled.Task.WaitAsync(guard);
            if (disposal is not null) Assert.False(disposal.IsCompleted);
            release.TrySetResult();

            if (stop == "cancel") {
                var cancelledCall = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(guard));
                Assert.Equal(caller.Token, cancelledCall.CancellationToken);
            } else {
                var error = await Assert.ThrowsAsync<RequestDispatchException>(() => pending.WaitAsync(guard));
                Assert.Equal(DispatchOutcome.NotSent, error.Outcome);
            }

            if (disposal is not null) await disposal.WaitAsync(guard);
            connection.Verify(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()), Times.Never);
            Assert.Empty(published);
        } finally {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task Correlate_Out_Of_Order_And_Duplicate_Replies_Consume_Before_Publish_And_Declare_No_Reply_Queue() {
        await using var h = new SessionHarness();
        var twoPublished  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (conn, channel, order, published, getConsumer) = CreateMockChannel((_, count, _) => {
            if (count == 2) {
                twoPublished.TrySetResult();
            }

            return ValueTask.CompletedTask;
        });
        h.Connections.Setup(c => c.GetConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(conn.Object);

        var deadline = BaseTime.AddSeconds(30);
        var first    = h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(new { s = "a" }), null, null, deadline);
        var second   = h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(new { s = "b" }), null, null, deadline);

        await twoPublished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var consumer = getConsumer()!;

        Assert.Equal("exchange", order[0]);
        Assert.Equal("consume", order[1]);
        Assert.Equal("publish", order[2]);
        Assert.Equal("publish", order[3]);

        var idA = published[0].Properties.CorrelationId!;
        var idB = published[1].Properties.CorrelationId!;
        Assert.NotEqual(idA, idB);
        Assert.Equal("amq.rabbitmq.reply-to", published[0].Properties.ReplyTo);
        Assert.Equal("application/octet-stream", published[0].Properties.ContentType);

        // Untrusted / tampered / wrong-deadline frames must not consume either waiter.
        var tampered = h.BuildProtectedReply(ProbeContract.Name, idA, deadline, "forged");
        tampered[^1] ^= 0xFF;
        await DeliverReplyAsync(consumer, idA, tampered);
        await DeliverReplyAsync(consumer, idA, h.BuildProtectedReply(ProbeContract.Name, idA, deadline.AddSeconds(5), "wrong-deadline"));
        Assert.False(first.IsCompleted);

        // Reply in reverse order (B then A), then repeat the first reply (A).
        await DeliverReplyAsync(consumer, idB, h.BuildProtectedReply(ProbeContract.Name, idB, deadline, "scope-b"));
        await DeliverReplyAsync(consumer, idA, h.BuildProtectedReply(ProbeContract.Name, idA, deadline, "scope-a"));
        await DeliverReplyAsync(consumer, idA, h.BuildProtectedReply(ProbeContract.Name, idA, deadline, "scope-a-dup"));

        Assert.Equal("scope-b", (await second).Body!.Value.GetString());
        Assert.Equal("scope-a", (await first).Body!.Value.GetString());

        channel.Verify(c => c.QueueDeclareAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_Cancellation_Before_Entry_While_Waiting_For_Write_Lock_And_After_Publish() {
        await using var h = new SessionHarness();
        var publishEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePublish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var (conn, _, _, published, getConsumer) = CreateMockChannel(async (_, count, ct) => {
            if (count == 1) {
                publishEntered.TrySetResult();
                await releasePublish.Task.WaitAsync(ct);
            }
        });
        h.Connections.Setup(c => c.GetConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(conn.Object);

        var deadline = BaseTime.AddSeconds(30);

        // 1. Cancellation before entry: exact caller token, zero publishes.
        using var preCts = new CancellationTokenSource();
        preCts.Cancel();
        var preErr = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(1), null, null, deadline, preCts.Token));
        Assert.Equal(preCts.Token, preErr.CancellationToken);
        Assert.Empty(published);

        // 2. First call holds WriteLock inside BasicPublishAsync; second cancels while waiting for WriteLock.
        var first = h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(1), null, null, deadline);
        await publishEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var lockWaitCts = new CancellationTokenSource();
        var second = h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(2), null, null, deadline, lockWaitCts.Token);
        lockWaitCts.Cancel();
        var lockErr = await Assert.ThrowsAsync<OperationCanceledException>(() => second);
        Assert.Equal(lockWaitCts.Token, lockErr.CancellationToken);
        Assert.Single(published);

        // First call still completes cleanly.
        releasePublish.TrySetResult();
        await DeliverReplyAsync(getConsumer()!, published[0].Properties.CorrelationId!,
            h.BuildProtectedReply(ProbeContract.Name, published[0].Properties.CorrelationId!, deadline, "ok-1"));
        Assert.Equal("ok-1", (await first).Body!.Value.GetString());

        // 3. Explicit cancellation AFTER publish ends only local wait with exact caller token.
        using var afterCts = new CancellationTokenSource();
        var third          = h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(3), null, null, deadline, afterCts.Token);
        while (published.Count < 2) {
            await Task.Yield();
        }

        afterCts.Cancel();
        var afterErr = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => third);
        Assert.Equal(afterCts.Token, afterErr.CancellationToken);
        Assert.Equal(2, published.Count);
    }

    [Fact]
    public async Task Classify_Mandatory_Unroutable_Return_As_NotSent_And_Blocked_Confirm_Or_Missing_Reply_As_Unknown() {
        await using var h = new SessionHarness();
        var mode = 0; // 0 = PublishException(IsReturn=true), 1 = BasicReturnAsync, 2 = blocked confirm, 3 = confirm without reply
        var confirmEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<IChannel>? channelRef = null;

        var (conn, channel, _, published, _) = CreateMockChannel(async (frame, _, ct) => {
            if (mode == 0) {
                throw new PublishException(1, isReturn: true);
            }

            if (mode == 1) {
                channelRef!.Raise(
                    c => c.BasicReturnAsync += null!,
                    channelRef.Object,
                    new BasicReturnEventArgs(312, "NO_ROUTE", "schemata.requests", frame.RoutingKey, frame.Properties, frame.Body, ct));
                return;
            }

            if (mode == 2) {
                confirmEntered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }

            if (mode == 3) {
                thirdPublished.TrySetResult();
            }
        });
        channelRef = channel;
        h.Connections.Setup(c => c.GetConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(conn.Object);

        // 1. Mandatory return via PublishException(IsReturn: true) -> NotSent.
        var errReturn = await Assert.ThrowsAsync<RequestDispatchException>(() =>
            h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(1), null, null, BaseTime.AddSeconds(10)));
        Assert.Equal(DispatchOutcome.NotSent, errReturn.Outcome);

        // 2. Mandatory return via BasicReturnAsync -> NotSent.
        mode = 1;
        var errBasicReturn = await Assert.ThrowsAsync<RequestDispatchException>(() =>
            h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(2), null, null, BaseTime.AddSeconds(10)));
        Assert.Equal(DispatchOutcome.NotSent, errBasicReturn.Outcome);

        // 3. Blocked publish confirmation expires on deadline -> Unknown (no resend).
        mode = 2;
        var blockedDeadline = h.Clock.GetUtcNow().AddSeconds(5);
        var blockedCall     = h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(3), null, null, blockedDeadline);
        await confirmEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        var errBlocked = await Assert.ThrowsAsync<RequestDispatchException>(() => blockedCall);
        Assert.Equal(DispatchOutcome.Unknown, errBlocked.Outcome);

        // 4. Confirmation succeeds without any reply -> deadline expires -> Unknown.
        mode = 3;
        var silentDeadline = h.Clock.GetUtcNow().AddSeconds(5);
        var silentCall     = h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(4), null, null, silentDeadline);
        await thirdPublished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        var errSilent = await Assert.ThrowsAsync<RequestDispatchException>(() => silentCall);
        Assert.Equal(DispatchOutcome.Unknown, errSilent.Outcome);
    }

    [Theory]
    [InlineData(false, false, DispatchOutcome.Unknown)]
    [InlineData(false, true, DispatchOutcome.NotSent)]
    [InlineData(true, false, DispatchOutcome.Unknown)]
    [InlineData(true, true, DispatchOutcome.NotSent)]
    public async Task Project_Publish_Failure_When_It_Wins(bool asynchronous, bool unroutable, DispatchOutcome expected) {
        await using var h = new SessionHarness();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new PublishException(1, isReturn: unroutable);
        var (connection, _, _, published, _) = CreateMockChannel((_, _, _) => {
            entered.SetResult();
            return asynchronous ? new ValueTask(confirmation.Task) : throw failure;
        });
        h.Connections.Setup(c => c.GetConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(connection.Object);
        var guard = TimeSpan.FromSeconds(5);

        try {
            var call = h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(1), null, null, BaseTime.AddSeconds(30));
            await entered.Task.WaitAsync(guard);
            if (asynchronous) {
                confirmation.SetException(failure);
            }

            var error = await Assert.ThrowsAsync<RequestDispatchException>(() => call.WaitAsync(guard));
            Assert.Equal(expected, error.Outcome);
            Assert.Same(failure, error.InnerException);
            Assert.Single(published);
        } finally {
            if (asynchronous) confirmation.TrySetResult();
        }
    }

    [Fact]
    public async Task Prefer_Trusted_Reply_That_Wins_Before_Publish_Confirmation_Failure_Or_Channel_Close() {
        await using var h  = new SessionHarness();
        var publishEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConfirm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var (conn, channel, _, published, getConsumer) = CreateMockChannel(async (_, _, _) => {
            publishEntered.TrySetResult();
            await releaseConfirm.Task;
            throw new PublishException(1, isReturn: false);
        });
        h.Connections.Setup(c => c.GetConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(conn.Object);

        var deadline = BaseTime.AddSeconds(30);
        var call     = h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(1), null, null, deadline);
        await publishEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var id = published[0].Properties.CorrelationId!;
        await DeliverReplyAsync(getConsumer()!, id, h.BuildProtectedReply(ProbeContract.Name, id, deadline, "won-first"));

        var result = await call;
        Assert.Equal("won-first", result.Body!.Value.GetString());

        // Subsequent confirm failure and channel shutdown must not affect the already-completed result.
        releaseConfirm.TrySetResult();
        channel.Raise(c => c.ChannelShutdownAsync += null!, channel.Object,
            new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "closed"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retire_Generation_On_Shutdown_Without_Resending_And_Isolate_Late_Old_Callbacks(bool blockConfirmation) {
        await using var h = new SessionHarness(maxInFlight: 2);
        var firstPublished  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDisposed   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst    = blockConfirmation ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;

        var (conn1, ch1, _, pub1, getConsumer1) = CreateMockChannel((_, _, _) => {
            firstPublished.SetResult();
            return releaseFirst is null ? ValueTask.CompletedTask : new ValueTask(releaseFirst.Task);
        });
        ch1.Setup(c => c.DisposeAsync())
           .Callback(() => firstDisposed.SetResult())
           .Returns(ValueTask.CompletedTask);
        var (conn2, ch2, _, pub2, getConsumer2) = CreateMockChannel((_, _, _) => {
            secondPublished.TrySetResult();
            return ValueTask.CompletedTask;
        });

        var callCount = 0;
        h.Connections.Setup(c => c.GetConnectionAsync(It.IsAny<CancellationToken>()))
                     .ReturnsAsync(() => Interlocked.Increment(ref callCount) == 1 ? conn1.Object : conn2.Object);

        var deadline = BaseTime.AddSeconds(30);
        var guard = TimeSpan.FromSeconds(5);
        var body = JsonSerializer.SerializeToElement("request");
        try {
            var firstRequest = h.Session.ExchangeAsync(ProbeContract, body, null, null, deadline);
            await firstPublished.Task.WaitAsync(guard);

            ch1.Raise(c => c.ChannelShutdownAsync += null!, ch1.Object,
                new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "dropped"));

            var error = await Assert.ThrowsAsync<RequestDispatchException>(() => firstRequest.WaitAsync(guard));
            Assert.Equal(DispatchOutcome.Unknown, error.Outcome);

            var nextRequest = h.Session.ExchangeAsync(ProbeContract, body, null, null, deadline);
            await secondPublished.Task.WaitAsync(guard);
            if (releaseFirst is not null) {
                Assert.False(firstDisposed.Task.IsCompleted);
                var full = await Assert.ThrowsAsync<RequestDispatchException>(() =>
                    h.Session.ExchangeAsync(ProbeContract, body, null, null, deadline).WaitAsync(guard));
                Assert.Equal(DispatchOutcome.NotSent, full.Outcome);
            }

            var newId = Assert.Single(pub2).Properties.CorrelationId!;
            await DeliverReplyAsync(getConsumer1()!, newId, h.BuildProtectedReply(ProbeContract.Name, newId, deadline, "stale-old-gen"));

            releaseFirst?.SetResult();
            await firstDisposed.Task.WaitAsync(guard);
            var oldId = Assert.Single(pub1).Properties.CorrelationId!;
            await DeliverReplyAsync(getConsumer2()!, oldId, h.BuildProtectedReply(ProbeContract.Name, oldId, deadline, "stale-old-call"));
            await DeliverReplyAsync(getConsumer2()!, newId, h.BuildProtectedReply(ProbeContract.Name, newId, deadline, "new"));
            Assert.Equal("new", (await nextRequest.WaitAsync(guard)).Body!.Value.GetString());
            Assert.Single(pub2);
        } finally {
            releaseFirst?.TrySetResult();
        }
    }

    [Fact]
    public async Task Enforce_MaxInFlight_Without_Queuing_Handle_Startup_Failures_Unsubscription_And_Drain_On_Dispose() {
        await using var h = new SessionHarness(maxInFlight: 1);
        var attempt = 0;

        // 1. ExchangeDeclare failure during startup -> NotSent, disposed, next call creates new generation.
        var failedChannelDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failCh = new Mock<IChannel>();
        failCh.SetupGet(c => c.IsOpen).Returns(true);
        failCh.Setup(c => c.ExchangeDeclareAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("declare-failed"));
        failCh.Setup(c => c.DisposeAsync())
              .Callback(() => failedChannelDisposed.TrySetResult())
              .Returns(ValueTask.CompletedTask);
        var failConn = new Mock<IConnection>();
        failConn.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(failCh.Object);

        // 2. Consumer unsubscribed during startup -> NotSent and generation released.
        var unsubCh = new Mock<IChannel>();
        unsubCh.SetupGet(c => c.IsOpen).Returns(true);
        unsubCh.Setup(c => c.ExchangeDeclareAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        unsubCh.Setup(c => c.BasicConsumeAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(),
            It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
               .Returns(async (string _, bool _, string _, bool _, bool _, IDictionary<string, object?>? _, IAsyncBasicConsumer consumer, CancellationToken ct) => {
                   await consumer.HandleBasicCancelAsync("ctag-direct", ct);
                   return "ctag-direct";
               });
        unsubCh.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var unsubConn = new Mock<IConnection>();
        unsubConn.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync(unsubCh.Object);

        // 3. Healthy generation for capacity & drain-on-dispose tests.
        var publishEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePublish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (okConn, okCh, _, okPub, getConsumer) = CreateMockChannel(async (_, count, _) => {
            if (count == 1) {
                return;
            }

            publishEntered.TrySetResult();
            await releasePublish.Task;
        });
        okCh.Setup(c => c.DisposeAsync())
            .Callback(() => disposedSignal.TrySetResult())
            .Returns(ValueTask.CompletedTask);

        h.Connections.Setup(c => c.GetConnectionAsync(It.IsAny<CancellationToken>()))
                     .ReturnsAsync(() => Interlocked.Increment(ref attempt) switch {
                         1 => failConn.Object,
                         2 => unsubConn.Object,
                         _ => okConn.Object,
                     });

        var deadline = BaseTime.AddSeconds(30);

        var errDeclare = await Assert.ThrowsAsync<RequestDispatchException>(() =>
            h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(1), null, null, deadline));
        Assert.Equal(DispatchOutcome.NotSent, errDeclare.Outcome);
        await failedChannelDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        failCh.Verify(c => c.DisposeAsync(), Times.Once);

        var errUnsub = await Assert.ThrowsAsync<RequestDispatchException>(() =>
            h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(2), null, null, deadline));
        Assert.Equal(DispatchOutcome.NotSent, errUnsub.Outcome);

        // Capacity = 1: second concurrent call rejected immediately as NotSent without queuing.
        var first = h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(3), null, null, deadline);
        while (okPub.Count < 1) {
            await Task.Yield();
        }

        var capErr = await Assert.ThrowsAsync<RequestDispatchException>(() =>
            h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(4), null, null, deadline));
        Assert.Equal(DispatchOutcome.NotSent, capErr.Outcome);
        Assert.Single(okPub);

        // Complete first call -> capacity released cleanly.
        var firstId = okPub[0].Properties.CorrelationId!;
        await DeliverReplyAsync(getConsumer()!, firstId, h.BuildProtectedReply(ProbeContract.Name, firstId, deadline, "cap-ok"));
        Assert.Equal("cap-ok", (await first).Body!.Value.GetString());

        // Start active write and call DisposeAsync: channel disposal must wait for active write to exit.
        var activeWrite = h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(5), null, null, deadline);
        await publishEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var disposeTask = h.Session.DisposeAsync().AsTask();
        Assert.False(disposedSignal.Task.IsCompleted);

        releasePublish.TrySetResult();
        var dispErr = await Assert.ThrowsAsync<RequestDispatchException>(() => activeWrite);
        Assert.Equal(DispatchOutcome.Unknown, dispErr.Outcome);

        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(disposedSignal.Task.IsCompleted);

        // Subsequent calls after disposal fail immediately as NotSent.
        var afterDispose = await Assert.ThrowsAsync<RequestDispatchException>(() =>
            h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(6), null, null, deadline));
        Assert.Equal(DispatchOutcome.NotSent, afterDispose.Outcome);
    }

    [Fact]
    public async Task Classify_Shutdown_Before_Publish_As_NotSent_And_Connection_Shutdown_After_Publish_As_Unknown() {
        await using var h = new SessionHarness();
        var writeEntered   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var (conn, channel, _, published, _) = CreateMockChannel(async (_, count, _) => {
            if (count == 1) {
                writeEntered.TrySetResult();
                await releaseFirst.Task;
            }
        });
        h.Connections.Setup(c => c.GetConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(conn.Object);

        var deadline = BaseTime.AddSeconds(30);
        var guard = TimeSpan.FromSeconds(5);

        try {
            var call1 = h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(1), null, null, deadline);
            await writeEntered.Task.WaitAsync(guard);
            var call2 = h.Session.ExchangeAsync(ProbeContract, JsonSerializer.SerializeToElement(2), null, null, deadline);

            conn.Raise(c => c.ConnectionShutdownAsync += null!, conn.Object,
                new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "conn-lost"));

            var err1 = await Assert.ThrowsAsync<RequestDispatchException>(() => call1.WaitAsync(guard));
            var err2 = await Assert.ThrowsAsync<RequestDispatchException>(() => call2.WaitAsync(guard));
            Assert.Equal(DispatchOutcome.Unknown, err1.Outcome);
            Assert.Equal(DispatchOutcome.NotSent, err2.Outcome);
            Assert.Single(published);
            channel.Verify(c => c.DisposeAsync(), Times.Never);

            var disposal = h.Session.DisposeAsync().AsTask();
            Assert.False(disposal.IsCompleted);
            releaseFirst.SetResult();
            await disposal.WaitAsync(guard);
            channel.Verify(c => c.DisposeAsync(), Times.Once);
        } finally {
            releaseFirst.TrySetResult();
        }
    }
}
