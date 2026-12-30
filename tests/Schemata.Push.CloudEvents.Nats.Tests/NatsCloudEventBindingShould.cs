using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Push.Skeleton;
using Xunit;

namespace Schemata.Push.CloudEvents.Nats.Tests;

[Trait("Layer", "Unit")]
public sealed class NatsCloudEventBindingShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Separate_Caller_Cancellation_From_An_Unconfirmed_Interrupted_Publish(bool callerCanceled) {
        using var cancellation = new CancellationTokenSource();
        var endpoint = new PushEndpoint(CloudEventsConstants.Provider, "receiver", Guid.NewGuid());
        var delivery = new PushDelivery("delivery", "n1", endpoint,
            PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "{}"u8), null, PushOptions.Default);
        var publisher = new Mock<NatsPublisher>(MockBehavior.Strict, TimeProvider.System, (INatsConnectionProvider?)null);
        publisher.Setup(p => p.PublishAsync("broker", "orders.paid", It.IsAny<ReadOnlyMemory<byte>>(), delivery, null, cancellation.Token))
            .Returns(() => {
                if (callerCanceled) {
                    cancellation.Cancel();
                    return ValueTask.FromCanceled<PushNotSent?>(cancellation.Token);
                }
                return ValueTask.FromException<PushNotSent?>(new IOException("client interrupted"));
            });
        var binding = new NatsCloudEventBinding(publisher.Object, new JsonCloudEventFormat(), TimeProvider.System);
        var target = new NatsCloudEventDestination("broker", "orders.paid", new HashSet<string>());
        var attempt = new PushAttempt(delivery, 1, DateTimeOffset.UnixEpoch);
        var value = new CloudEvent("e1", "/orders", "example.paid", [], new CloudData.Json("{\"n\":1}"u8.ToArray()));
        if (callerCanceled) {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await binding.SendAsync(target, value, attempt, cancellation.Token));
        } else {
            var outcome = await binding.SendAsync(target, value, attempt, cancellation.Token);
            Assert.IsNotType<PushNotSent>(outcome);
            Assert.Equal(TransportStatus.Unknown, outcome.Status);
            Assert.Equal("nats.transport_error", outcome.Reason);
        }
        publisher.Verify(p => p.PublishAsync("broker", "orders.paid", It.IsAny<ReadOnlyMemory<byte>>(), delivery, null, cancellation.Token), Times.Once);
    }
}
