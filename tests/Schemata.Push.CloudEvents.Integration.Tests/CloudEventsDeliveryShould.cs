using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Push.CloudEvents.Http;
using Schemata.Push.CloudEvents.Nats;
using Schemata.Push.Foundation;
using Schemata.Push.Skeleton;
using Schemata.Push.Tests.Fixtures;
using Xunit;

namespace Schemata.Push.CloudEvents.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class CloudEventsDeliveryShould
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Project_The_Original_Notification_For_Structured_Http_And_Nats() {
        var occurred = Now.AddSeconds(-1);
        var content = PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "{\"amount\":19}"u8);
        var posts = new List<byte[]>();
        var http = ManagedPushHost.HttpFactory(async (request, ct) => {
            var body = await request.Content!.ReadAsByteArrayAsync(ct);
            if (request.Options.TryGetValue(PushHttpHandler.BeforeSend, out var admit)
             && await admit(body, static () => { }, ct) is { } denied) throw new PushHttpAdmissionException(denied);
            posts.Add(body);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        var publications = new List<byte[]>();
        var nats = new Mock<NatsPublisher>(MockBehavior.Strict, TimeProvider.System, (INatsConnectionProvider?)null);
        nats.Setup(value => value.PublishAsync("broker", "orders.paid", It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<PushDelivery>(),
                It.IsAny<Func<CancellationToken, ValueTask<PushNotSent?>>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, string _, ReadOnlyMemory<byte> bytes, PushDelivery _, Func<CancellationToken, ValueTask<PushNotSent?>>? admit, CancellationToken ct) => {
                if (admit is not null && await admit(ct) is { } denied) return denied;
                publications.Add(bytes.ToArray());
                return null;
            });
        await using var host = await ManagedPushHost.StartAsync(schema => schema.UsePush().AddCloudEvents().UseHttp().UseNats(), services => {
            services.AddSingleton(http);
            services.AddSingleton(nats.Object);
        });
        var web = await host.EnrollAsync(CloudEventsConstants.Provider, "ep-a", "https://receiver.example.test/cloud-events", new() {
            [CloudEventsConstants.RegistrationBinding] = CloudEventsConstants.Bindings.Http,
        });
        var broker = await host.EnrollAsync(CloudEventsConstants.Provider, "nats", "orders.paid", new() {
            [CloudEventsConstants.RegistrationBinding] = CloudEventsConstants.Bindings.Nats,
            [CloudEventsConstants.RegistrationConnection] = "broker",
        });
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IPushService>().SendAsync(new PushNotification("payment-17", content,
            new FixedTarget([new(web.Reference, web.Version), new(broker.Reference, broker.Version)], "payment.authorized"),
            PushOptions.Default, "payments/payment-17", "/billing", occurred));

        var sent = Assert.Single(posts);
        Assert.Equal(sent, Assert.Single(publications));
        using var json = JsonDocument.Parse(sent);
        var root = json.RootElement;
        Assert.Equal("payment-17", root.GetProperty("id").GetString());
        Assert.Equal("/billing", root.GetProperty("source").GetString());
        Assert.Equal("payment.authorized", root.GetProperty("type").GetString());
        Assert.Equal("payments/payment-17", root.GetProperty("subject").GetString());
        Assert.Equal(occurred, root.GetProperty("time").GetDateTimeOffset());
        Assert.Equal(19, root.GetProperty("data").GetProperty("amount").GetInt32());
    }
}
