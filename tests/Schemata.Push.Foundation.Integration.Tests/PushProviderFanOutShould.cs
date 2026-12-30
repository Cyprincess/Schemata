using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Push.CloudEvents;
using Schemata.Push.CloudEvents.Http;
using Schemata.Push.CloudEvents.Nats;
using Schemata.Push.CloudEvents.Tests;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Advisors;
using Schemata.Push.StandardWebhooks;
using Schemata.Push.Tests.Fixtures;
using Xunit;

namespace Schemata.Push.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class PushProviderFanOutShould
{
    [Theory]
    [InlineData(false, "pair")]
    [InlineData(true, "pair")]
    [InlineData(false, "revoked")]
    [InlineData(true, "revoked")]
    [InlineData(false, "nats")]
    [InlineData(true, "nats")]
    [InlineData(false, "missing-topic")]
    [InlineData(true, "missing-topic")]
    public async Task Deliver_To_Mixed_Fixed_Targets_In_Order_Even_When_One_Provider_Declines(bool reverse, string scenario) {
        var occurred = new DateTimeOffset(2026, 12, 19, 9, 59, 59, TimeSpan.Zero);
        var content = PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "{\"amount\":19}"u8);
        var posts = new ConcurrentQueue<string>();
        await using var peer = await CloudEventHttpPeer.StartAsync(context => {
            posts.Enqueue(context.Request.Path.ToString());
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            return Task.CompletedTask;
        });
        var cloudUri = new Uri(peer.Address, "/cloud-events");
        var standardUri = new Uri(peer.Address, "/standard-webhooks");
        using var http = peer.CreateClient([cloudUri, standardUri]);
        var observer = new OutcomeObserver();
        var deliveries = new List<PushDelivery>();
        var advisor = new Mock<IPushDeliveryAdvisor>(MockBehavior.Strict);
        advisor.SetupGet(value => value.Order).Returns(0);
        advisor.Setup(value => value.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<PushDelivery>(), It.IsAny<CancellationToken>()))
            .Callback((AdviceContext _, PushDelivery delivery, CancellationToken _) => deliveries.Add(delivery))
            .ReturnsAsync(AdviseResult.Continue);
        var publications = 0;
        var nats = new Mock<NatsPublisher>(MockBehavior.Strict, TimeProvider.System, (INatsConnectionProvider?)null);
        nats.Setup(value => value.PublishAsync("broker", "orders.paid", It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<PushDelivery>(),
                It.IsAny<Func<CancellationToken, ValueTask<PushNotSent?>>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, string _, ReadOnlyMemory<byte> _, PushDelivery _, Func<CancellationToken, ValueTask<PushNotSent?>>? admit, CancellationToken ct) => {
                if (admit is not null && await admit(ct) is { } denied) return denied;
                publications++;
                return null;
            });
        Func<CancellationToken, Task>? revoke = null;
        using var sending = new RevokeHandler(http, cloudUri, ct => revoke is null ? Task.CompletedTask : revoke(ct));
        await using var host = await ManagedPushHost.StartAsync(schema => {
            var push = schema.UsePush();
            push.AddCloudEvents().UseHttp().UseNats();
            push.AddStandardWebhooks().UseSymmetricSigning();
        }, services => {
            services.AddSingleton(ManagedPushHost.HttpFactory(sending));
            services.AddSingleton<TimeProvider>(new FixedTime(occurred.AddSeconds(1)));
            services.AddSingleton(nats.Object);
            services.AddSingleton(advisor.Object);
            services.AddSingleton<IPushDeliveryObserver>(observer);
        });
        var cloud = await host.EnrollAsync(CloudEventsConstants.Provider, "ep-a", cloudUri.OriginalString, new() {
            [CloudEventsConstants.RegistrationBinding] = CloudEventsConstants.Bindings.Http,
        });
        var standard = await host.EnrollAsync(StandardWebhookConstants.Provider, "partner-b", standardUri.OriginalString,
            credentials: new() { ["whsec"] = "whsec_" + Convert.ToBase64String("loopback-test-webhooks-key"u8) });
        var endpoints = new List<PushEndpoint> { cloud, standard };
        if (scenario is "nats" or "missing-topic") {
            endpoints.Add(await host.EnrollAsync(CloudEventsConstants.Provider, "nats", "orders.paid", new() {
                [CloudEventsConstants.RegistrationBinding] = CloudEventsConstants.Bindings.Nats,
                [CloudEventsConstants.RegistrationConnection] = "broker",
            }));
        }
        if (scenario == "revoked") {
            revoke = async ct => {
                await using var revoking = host.Services.CreateAsyncScope();
                var services = revoking.ServiceProvider;
                var row = await services.GetRequiredService<ISubscriptionTargets>().FindAsync(cloud, ct);
                Assert.NotNull(row);
                await services.GetRequiredService<IPushSubscriptionManager>().RemoveAsync("users/alice", cloud.Reference, cloud.Version, row.Timestamp, ct);
            };
        }
        if (reverse) endpoints.Reverse();
        var notification = new PushNotification("payment-17", content,
            new FixedTarget([.. endpoints.Select(endpoint => new SubscriptionRef(endpoint.Reference, endpoint.Version))],
                scenario == "missing-topic" ? null : "payment.authorized"), PushOptions.Default, "payments/payment-17", "/billing", occurred);
        await using var scope = host.Services.CreateAsyncScope();
        var result = Assert.IsType<PushExecuted>(await scope.ServiceProvider.GetRequiredService<IPushService>().SendAsync(notification));
        Assert.Equal(endpoints, deliveries.Select(delivery => delivery.Endpoint));
        Assert.All(deliveries, delivery => {
            Assert.Equal("payment-17", delivery.NotificationId);
            Assert.Equal(PushConstants.Content.Json, delivery.Content.Contract);
            Assert.Equal(PushConstants.MediaTypes.Json, delivery.Content.MediaType);
            Assert.True(delivery.Content.Bytes.Span.SequenceEqual("{\"amount\":19}"u8));
            Assert.Equal(scenario == "missing-topic" ? null : "payment.authorized", delivery.Topic);
            Assert.Equal("payments/payment-17", delivery.Subject);
            Assert.Equal("/billing", delivery.Source);
            Assert.Equal(occurred, delivery.OccurredAt);
        });
        Assert.Equal(endpoints, result.Report.Outcomes.Select(outcome => outcome.Endpoint));
        Assert.Equal(result.Report.Outcomes.ToArray(), observer.Outcomes.ToArray());
        var sibling = Assert.Single(result.Report.Outcomes, outcome => outcome.Endpoint == standard);
        Assert.Equal(TransportStatus.Accepted, sibling.Result.Status);
        Assert.Equal(1, sibling.Attempt);

        var cloudOutcome = Assert.Single(result.Report.Outcomes, outcome => outcome.Endpoint == cloud);
        if (scenario is "revoked" or "missing-topic") {
            Assert.Equal(scenario == "revoked" ? TransportStatus.Revoked : TransportStatus.Rejected, cloudOutcome.Result.Status);
            Assert.IsType<PushNotSent>(cloudOutcome.Result);
            Assert.Null(cloudOutcome.Attempt);
            Assert.Null(cloudOutcome.StartedAt);
            Assert.Equal("/standard-webhooks", Assert.Single(posts));
        } else {
            Assert.Equal(TransportStatus.Accepted, cloudOutcome.Result.Status);
            Assert.Equal(1, cloudOutcome.Attempt);
            string[] expected = reverse ? ["/standard-webhooks", "/cloud-events"] : ["/cloud-events", "/standard-webhooks"];
            Assert.Equal(expected, posts.ToArray());
        }

        if (scenario is "nats" or "missing-topic") {
            var publication = Assert.Single(result.Report.Outcomes, outcome => outcome.Endpoint != cloud && outcome.Endpoint != standard);
            Assert.Equal(scenario == "nats" ? TransportStatus.Unknown : TransportStatus.Rejected, publication.Result.Status);
            Assert.Equal(scenario == "nats" ? 1 : (int?)null, publication.Attempt);
        }
        Assert.Equal(scenario == "nats" ? 1 : 0, publications);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class OutcomeObserver : IPushDeliveryObserver
    {
        public List<DeliveryOutcome> Outcomes { get; } = new();
        public int Order => 0;

        public ValueTask ObserveAsync(DeliveryOutcome outcome, CancellationToken ct = default) {
            Outcomes.Add(outcome);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RevokeHandler(HttpMessageHandler inner, Uri cloudUri, Func<CancellationToken, Task> onCloud) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            if (request.RequestUri == cloudUri) await onCloud(ct);
            return await base.SendAsync(request, ct);
        }
    }
}
