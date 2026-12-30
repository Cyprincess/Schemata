using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Core;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Push.CloudEvents;
using Schemata.Push.Foundation;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Advisors;
using Schemata.Push.Skeleton.Models;
using Schemata.Push.StandardWebhooks;
using Schemata.Push.Tests.Fixtures;
using Schemata.Push.WebPush;
using Schemata.Tests.Shared;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Schemata.Push.Foundation.Integration.Tests;

public sealed class PushProviderDispatchShould
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 19, 14, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deliver_One_Dispatched_Notification_Through_Both_Selected_Providers(bool rabbitMqBeforePush) {
        using var broker = new BrokerPair(serviceName: $"proto-sep-{rabbitMqBeforePush}", autoForward: true);
        var clock        = new Fixtures.PushSchedulingFixture.MutableTimeProvider(BaseTime);
        using var guard = new CancellationTokenSource(BrokerPair.Timeout);

        await using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync(guard.Token);

        var swUri = new Uri("https://sw.example.test/hook");
        var ceBinUri = new Uri("https://ce-bin.example.test/events");
        var ceJsonUri = new Uri("https://ce-json.example.test/events");
        const string origin = "sender.example.test";

        var swSecretBytes = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

        var calls = new List<(HttpMethod Method, Uri Uri, byte[] Body, HashSet<string> Headers)>();
        var deliveries = new List<PushDelivery>();
        var webPushCredentials = new Mock<IWebPushCredentials>(MockBehavior.Strict);
        var http = ManagedPushHost.HttpFactory(async (req, token) => {
            byte[] body = req.Content is null ? [] : await req.Content.ReadAsByteArrayAsync(token);
            if (req.Options.TryGetValue(PushHttpHandler.BeforeSend, out var admit) && await admit(body, static () => { }, token) is { } denied) {
                throw new PushHttpAdmissionException(denied);
            }
            var headers = req.Headers.Select(header => header.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (req.Content is { } content) {
                headers.UnionWith(content.Headers.Select(header => header.Key));
            }
            calls.Add((req.Method, req.RequestUri!, body, headers));
            if (req.Method == HttpMethod.Options) {
                var optionsResp = new HttpResponseMessage(HttpStatusCode.OK);
                optionsResp.Headers.TryAddWithoutValidation("WebHook-Allowed-Origin", origin);
                optionsResp.Headers.TryAddWithoutValidation("WebHook-Allowed-Rate", "60");
                return optionsResp;
            }

            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });

        void ConfigureHost(IServiceCollection services, bool isWorker) {
            services.AddLogging();
            if (rabbitMqBeforePush) {
                if (isWorker) {
                    broker.ConfigureWorker(services);
                } else {
                    broker.ConfigureClient(services);
                }
            }

            var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
            var pushBuilder = builder.UsePush();
            pushBuilder.AddStandardWebhooks().UseSymmetricSigning();
            pushBuilder.AddCloudEvents().UseHttpWebHooks();
            pushBuilder.AddWebPush(options => options.Subject = "mailto:ops@example.test");
            builder.Invoke(services);

            if (!rabbitMqBeforePush) {
                if (isWorker) {
                    broker.ConfigureWorker(services);
                } else {
                    broker.ConfigureClient(services);
                }
            }

            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            if (isWorker) {
                services.Replace(ServiceDescriptor.Singleton(http));
                services.AddSingleton(webPushCredentials.Object);
                services.AddSingleton<CloudEventProjection, OptionalDataProjection>();
                services.AddSingleton<IPushDeliveryAdvisor>(new CaptureDelivery(deliveries));
                ManagedPushHost.AddRepository(services, database);
            }
        }

        var clientServices = new ServiceCollection();
        ConfigureHost(clientServices, isWorker: false);
        var workerServices = new ServiceCollection();
        ConfigureHost(workerServices, isWorker: true);

        await using var clientRoot = clientServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var workerRoot = workerServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await ManagedPushHost.CreateDatabaseAsync(workerRoot);
        var swEndpoint = await ManagedPushHost.EnrollAsync(workerRoot, StandardWebhookConstants.Provider, "ep_1", swUri.OriginalString,
            credentials: new() { ["whsec"] = "whsec_" + Convert.ToBase64String(swSecretBytes) }, ct: guard.Token);
        var ceBinEndpoint = await ManagedPushHost.EnrollAsync(workerRoot, CloudEventsConstants.Provider, "ce-bin-1", ceBinUri.OriginalString,
            metadata: CloudMetadata("binary", "first-send"), credentials: new() { ["authorization"] = "Bearer ce-bin-token" }, ct: guard.Token);
        var ceJsonEndpoint = await ManagedPushHost.EnrollAsync(workerRoot, CloudEventsConstants.Provider, "ce-json-1", ceJsonUri.OriginalString,
            metadata: CloudMetadata("structured", "approved"), credentials: new() { ["authorization"] = "Bearer ce-json-token" }, ct: guard.Token);
        var wpEndpoint = await ManagedPushHost.EnrollAsync(workerRoot, WebPushConstants.Provider, "browser-1",
            "https://push.example.test/sub/1", ct: guard.Token);

        Dictionary<string, string?> CloudMetadata(string mode, string consent) => new() {
            ["cloudevents.binding"] = "http-webhooks",
            ["cloudevents.mode"] = mode,
            ["cloudevents.origin"] = origin,
            ["cloudevents.consent"] = consent,
            ["cloudevents.requested_rate"] = "60",
        };

        await broker.RunDomainWorkerAsync(workerRoot, guard.Token, async ct => {
            await using var scope = clientRoot.CreateAsyncScope();
            var push = scope.ServiceProvider.GetRequiredService<IPushService>();
            async Task<PushReport> Send(PushNotification notification) {
                var before = broker.Requests.Count;
                var executed = Assert.IsType<PushExecuted>(await broker.ObserveDispatchAsync(push.SendAsync(notification, ct).AsTask(), ct));
                Assert.Equal(before + 1, broker.Requests.Count);
                return executed.Report;
            }

            var payload = """{"event":"invoice.paid","amount": 1999}"""u8.ToArray();
            var content = PushContent.FromBytes(PushConstants.Content.Json, "application/json", payload);
            var both = new PushNotification("invoice-001", content,
                new FixedTarget([new(swEndpoint.Reference, swEndpoint.Version), new(ceBinEndpoint.Reference, ceBinEndpoint.Version)], "invoice.paid"),
                PushOptions.Default, Subject: "invoices/001", Source: "/billing", OccurredAt: BaseTime.AddMinutes(-2));
            var sent = await Send(both);
            Assert.Equal(PushSummary.AllAccepted, sent.Summary);
            Assert.Equal(2, sent.Outcomes.Length);
            Assert.Equal(swEndpoint, Assert.Single(sent.Outcomes, outcome => outcome.Endpoint.Provider == StandardWebhookConstants.Provider).Endpoint);
            Assert.Equal(ceBinEndpoint, Assert.Single(sent.Outcomes, outcome => outcome.Endpoint.Provider == CloudEventsConstants.Provider).Endpoint);

            Assert.Equal(2, deliveries.Count);
            Assert.Single(deliveries, delivery => delivery.Endpoint == swEndpoint);
            Assert.Single(deliveries, delivery => delivery.Endpoint == ceBinEndpoint);
            foreach (var delivery in deliveries) {
                Assert.Equal(("invoice-001", "invoice.paid", "invoices/001", "/billing", (DateTimeOffset?)BaseTime.AddMinutes(-2)),
                    (delivery.NotificationId, delivery.Topic, delivery.Subject, delivery.Source, delivery.OccurredAt));
                Assert.Equal(payload, delivery.Content.Bytes.ToArray());
            }
            var standard = Assert.Single(calls, call => call.Uri == swUri);
            Assert.Equal(HttpMethod.Post, standard.Method);
            Assert.Equal(payload, standard.Body);
            Assert.Contains("webhook-signature", standard.Headers);
            Assert.DoesNotContain(standard.Headers, name => name.StartsWith("ce-", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain("WebHook-Request-Origin", standard.Headers);

            var options = Assert.Single(calls, call => call.Method == HttpMethod.Options && call.Uri == ceBinUri);
            var posts = calls.Where(call => call.Method == HttpMethod.Post).ToArray();
            Assert.Equal(2, posts.Length);
            var binary = Assert.Single(posts, call => call.Uri == ceBinUri);
            Assert.Equal(payload, binary.Body);
            Assert.Contains("WebHook-Request-Origin", options.Headers);
            Assert.Contains("ce-id", binary.Headers);
            foreach (var headers in new[] { options.Headers, binary.Headers }) {
                Assert.DoesNotContain("webhook-id", headers);
                Assert.DoesNotContain("webhook-signature", headers);
            }

            var beforeRejected = calls.Count;
            var beforeMissing = deliveries.Count;
            var missing = Assert.Single((await Send(both with {
                Id = "missing-source",
                Target = new FixedTarget([new(ceBinEndpoint.Reference, ceBinEndpoint.Version)], "invoice.paid"),
                Source = null,
            })).Outcomes);
            AssertNotSent(ceBinEndpoint, "cloudevents.missing_source", missing);
            Assert.Null(Assert.Single(deliveries.Skip(beforeMissing)).Source);

            foreach (var mediaType in new[] { "application/vnd.invoice+json", "application/json; charset=utf-8" }) {
                var before = deliveries.Count;
                var unsupported = Assert.Single((await Send(both with {
                    Id = "unsupported-content",
                    Content = content with { MediaType = mediaType },
                    Target = new FixedTarget([new(wpEndpoint.Reference, wpEndpoint.Version)]),
                })).Outcomes);
                AssertNotSent(wpEndpoint, "unsupported_content", unsupported);
                Assert.Equal(mediaType, Assert.Single(deliveries.Skip(before)).Content.MediaType);
            }
            Assert.Equal(beforeRejected, calls.Count);
            webPushCredentials.VerifyNoOtherCalls();

            var samples = new (string Topic, string Contract, string MediaType, byte[] Body)[] {
                ("missing", PushConstants.Content.Bytes, "application/octet-stream", []),
                ("json-null", PushConstants.Content.Json, "application/json", "null"u8.ToArray()),
                ("empty-binary", PushConstants.Content.Bytes, "application/octet-stream", []),
                ("empty-text", PushConstants.Content.Text, "text/plain", []),
                ("nonempty-json", PushConstants.Content.Json, "application/json", """{"k":  42}"""u8.ToArray()),
            };
            foreach (var (topic, contract, mediaType, body) in samples) {
                var beforeDelivery = deliveries.Count;
                var beforeHttp = calls.Count;
                var result = await Send(new PushNotification($"notif_{topic}", PushContent.FromBytes(contract, mediaType, body),
                    new FixedTarget([new(ceJsonEndpoint.Reference, ceJsonEndpoint.Version)], topic), PushOptions.Default, Source: "/src"));
                Assert.Equal(PushSummary.AllAccepted, result.Summary);
                Assert.Equal(ceJsonEndpoint, Assert.Single(result.Outcomes).Endpoint);

                var delivered = Assert.Single(deliveries.Skip(beforeDelivery));
                Assert.Equal((topic, contract, mediaType), (delivered.Topic, delivered.Content.Contract, delivered.Content.MediaType));
                Assert.Equal(body, delivered.Content.Bytes.ToArray());
                var post = Assert.Single(calls.Skip(beforeHttp));
                Assert.Equal((HttpMethod.Post, ceJsonUri), (post.Method, post.Uri));
            }
        });
    }

    private static void AssertNotSent(PushEndpoint endpoint, string reason, DeliveryOutcome outcome) {
        Assert.Equal(endpoint, outcome.Endpoint);
        var rejected = Assert.IsType<PushNotSent>(outcome.Result);
        Assert.Equal((TransportStatus.Rejected, reason), (rejected.Status, rejected.Reason));
        Assert.Null(outcome.Attempt);
        Assert.Null(outcome.StartedAt);
    }

    private sealed class CaptureDelivery(List<PushDelivery> deliveries) : IPushDeliveryAdvisor
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext context, PushDelivery delivery, CancellationToken ct = default) {
            deliveries.Add(delivery);
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class OptionalDataProjection : CloudEventProjection
    {
        public override CloudEvent Project(PushDelivery delivery) {
            var value = base.Project(delivery);
            return value.Type == "missing" ? value with { Data = new CloudData.Missing() } : value;
        }
    }
}
