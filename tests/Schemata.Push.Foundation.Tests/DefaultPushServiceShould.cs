using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Commands;
using Xunit;

namespace Schemata.Push.Foundation.Tests;

public sealed class DefaultPushServiceShould
{
    [Fact]
    public async Task SendAsync_Dispatches_Immediate_Request_With_Host_Clock() {
        var now = new DateTimeOffset(2026, 5, 1, 10, 30, 0, TimeSpan.Zero);
        SendPushRequest? captured = null;
        var expected = new PushExecuted(
            "payment-1",
            PushMode.Immediate,
            new PushReport("payment-1", PushSummary.Unmatched, []));

        var dispatcher = new Mock<IRequestDispatcher>(MockBehavior.Strict);
        dispatcher.Setup(d => d.SendAsync<SendPushRequest, PushResult>(It.IsAny<SendPushRequest>(), It.IsAny<CancellationToken>()))
                  .Callback((SendPushRequest req, CancellationToken _) => captured = req)
                  .ReturnsAsync(expected);

        using var cts = new CancellationTokenSource();
        var service   = new DefaultPushService(dispatcher.Object, new FixedTimeProvider(now));
        var content   = PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "hello"u8);
        var message   = new PushNotification("payment-1", content, new RecipientTarget("merchants/acme"), PushOptions.Default, "payments/1");

        var result = await service.SendAsync(message, cts.Token);

        Assert.Same(expected, result);
        Assert.NotNull(captured);
        Assert.Same(message, captured.Notification);
        Assert.Equal(PushMode.Immediate, captured.Mode);
        Assert.Equal(now, captured.SubmittedAt);
        Assert.Null(captured.At);
        dispatcher.Verify(d => d.SendAsync<SendPushRequest, PushResult>(It.IsAny<SendPushRequest>(), cts.Token), Times.Once);
    }

    [Fact]
    public async Task EnqueueAsync_Dispatches_Queued_Request_With_Null_At() {
        var now = new DateTimeOffset(2026, 5, 1, 11, 0, 0, TimeSpan.Zero);
        SendPushRequest? captured = null;
        var expected = new PushAccepted(
            "payment-2",
            PushMode.Queued,
            new Operation { CanonicalName = "operations/op-2" });

        var dispatcher = new Mock<IRequestDispatcher>(MockBehavior.Strict);
        dispatcher.Setup(d => d.SendAsync<SendPushRequest, PushResult>(It.IsAny<SendPushRequest>(), It.IsAny<CancellationToken>()))
                  .Callback((SendPushRequest req, CancellationToken _) => captured = req)
                  .ReturnsAsync(expected);

        var service = new DefaultPushService(dispatcher.Object, new FixedTimeProvider(now));
        var content = PushContent.FromBytes(PushConstants.Content.Bytes, PushConstants.MediaTypes.OctetStream, new byte[] { 1, 2 });
        var message = new PushNotification("payment-2", content, new TopicTarget("alerts"), PushOptions.Default);

        var result = await service.EnqueueAsync(message);

        Assert.Same(expected, result);
        Assert.NotNull(captured);
        Assert.Equal(PushMode.Queued, captured.Mode);
        Assert.Equal(now, captured.SubmittedAt);
        Assert.Null(captured.At);
    }

    [Fact]
    public async Task ScheduleAsync_Dispatches_Scheduled_Request_With_Explicit_At() {
        var now = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
        var due = now.AddHours(2);
        SendPushRequest? captured = null;
        var expected = new PushAccepted(
            "payment-17",
            PushMode.Scheduled,
            new Operation {
                CanonicalName = "operations/op-17",
                Metadata      = new() { StartTime = due.UtcDateTime },
            });

        var dispatcher = new Mock<IRequestDispatcher>(MockBehavior.Strict);
        dispatcher.Setup(d => d.SendAsync<SendPushRequest, PushResult>(It.IsAny<SendPushRequest>(), It.IsAny<CancellationToken>()))
                  .Callback((SendPushRequest req, CancellationToken _) => captured = req)
                  .ReturnsAsync(expected);

        var service = new DefaultPushService(dispatcher.Object, new FixedTimeProvider(now));
        var payload = new byte[] { 0, 255, 1, 128 };
        var message = new PushNotification(
            "payment-17",
            new("test.bytes.v1", "application/octet-stream", payload),
            new RecipientTarget("merchants/acme", "orders.paid"),
            PushOptions.Default);

        var submitted = await service.ScheduleAsync(message, due);

        var accepted = Assert.IsType<PushAccepted>(submitted);
        Assert.Equal(due.UtcDateTime, accepted.Operation.Metadata?.StartTime);
        Assert.Equal("payment-17", accepted.NotificationId);
        Assert.NotNull(captured);
        Assert.Equal(PushMode.Scheduled, captured.Mode);
        Assert.Equal(now, captured.SubmittedAt);
        Assert.Equal(due, captured.At);
        Assert.Equal("orders.paid", Assert.IsType<RecipientTarget>(captured.Notification.Target).Topic);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
