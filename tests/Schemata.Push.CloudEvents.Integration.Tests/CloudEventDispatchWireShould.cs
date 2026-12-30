using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Push.CloudEvents.Http.WebHooks;
using Schemata.Push.Foundation;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Models;
using Schemata.Push.Tests.Fixtures;
using Xunit;

namespace Schemata.Push.CloudEvents.Integration.Tests;

public sealed class CloudEventDispatchWireShould
{
    private const string Origin = "sender.example.test";
    private const string Address = "https://receiver.example.test/events";

    [Fact]
    public async Task Binary_Webhook_Uses_Consent_And_CloudEvent_Headers_And_Skips_Missing_Source() {
        var (http, calls) = CaptureReceiver();
        await using var host = await ManagedPushHost.StartAsync(schema => schema.UsePush().AddCloudEvents().UseHttpWebHooks(),
            services => services.AddSingleton(http));
        var endpoint = await host.EnrollAsync(CloudEventsConstants.Provider, "receiver", Address, Metadata("binary", "first-send"),
            credentials: new() { ["authorization"] = "Bearer binary-token" });
        var occurredAt = new DateTimeOffset(2026, 12, 19, 14, 0, 0, TimeSpan.Zero);
        var bytes = """{"event":"invoice.paid","amount":1999}"""u8.ToArray();
        var notification = new PushNotification("invoice-001", PushContent.FromBytes(PushConstants.Content.Json, "application/json", bytes),
            new FixedTarget([new(endpoint.Reference, endpoint.Version)], "invoice.paid"), PushOptions.Default,
            Subject: "invoices/001", Source: "/billing", OccurredAt: occurredAt);

        Assert.Equal(TransportStatus.Accepted, (await SendAsync(host, notification)).Result.Status);
        Assert.Collection(calls, options => {
            Assert.Equal(HttpMethod.Options, options.Method);
            Assert.Equal(Origin, Assert.Single(options.Headers["WebHook-Request-Origin"]));
        }, post => {
            Assert.Equal(HttpMethod.Post, post.Method);
            Assert.Equal(bytes, post.Body);
            Assert.Equal("invoice-001", Assert.Single(post.Headers["ce-id"]));
            Assert.Equal("/billing", Assert.Single(post.Headers["ce-source"]));
            Assert.Equal("invoice.paid", Assert.Single(post.Headers["ce-type"]));
            Assert.Equal("invoices/001", Assert.Single(post.Headers["ce-subject"]));
            Assert.Equal("Bearer binary-token", Assert.Single(post.Headers["Authorization"]));
            Assert.Equal(occurredAt, DateTimeOffset.Parse(Assert.Single(post.Headers["ce-time"]), CultureInfo.InvariantCulture));
            Assert.DoesNotContain("webhook-id", post.Headers.Keys);
            Assert.DoesNotContain("webhook-signature", post.Headers.Keys);
        });

        var refused = await SendAsync(host, notification with { Id = "missing-source", Source = null });
        Assert.Equal("cloudevents.missing_source", Assert.IsType<PushNotSent>(refused.Result).Reason);
        Assert.Null(refused.Attempt);
        Assert.Null(refused.StartedAt);
        Assert.Equal(2, calls.Count);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("json-null")]
    [InlineData("empty-binary")]
    [InlineData("empty-text")]
    [InlineData("nonempty-json")]
    public async Task Structured_Webhook_Preserves_Data_Kind_And_Typed_Extension_Attributes(string kind) {
        var (http, calls) = CaptureReceiver();
        await using var host = await ManagedPushHost.StartAsync(schema => schema.UsePush().AddCloudEvents().UseHttpWebHooks(), services => {
            services.AddSingleton(http);
            services.AddSingleton<CloudEventProjection, Projection>();
        });
        var endpoint = await host.EnrollAsync(CloudEventsConstants.Provider, "receiver", Address, Metadata("structured", "approved"),
            credentials: new() { ["authorization"] = "Bearer structured-token" });
        var content = kind switch {
            "json-null" => PushContent.FromBytes(PushConstants.Content.Json, "application/json", "null"u8),
            "empty-text" => PushContent.FromBytes(PushConstants.Content.Text, "text/plain", []),
            "nonempty-json" => PushContent.FromBytes(PushConstants.Content.Json, "application/json", """{"k":  42}"""u8),
            _ => PushContent.FromBytes(PushConstants.Content.Bytes, "application/octet-stream", []),
        };
        var notification = new PushNotification("structured-" + kind, content,
            new FixedTarget([new(endpoint.Reference, endpoint.Version)], kind), PushOptions.Default, Source: "/src");

        Assert.Equal(TransportStatus.Accepted, (await SendAsync(host, notification)).Result.Status);
        var post = Assert.Single(calls);
        Assert.Equal(HttpMethod.Post, post.Method);
        using var doc = JsonDocument.Parse(post.Body);
        var payload = doc.RootElement;
        Assert.Equal(JsonValueKind.True, payload.GetProperty("extbool").ValueKind);
        Assert.Equal(-42, payload.GetProperty("extint").GetInt32());
        Assert.Equal("https://schema.example.test/v1", payload.GetProperty("exturi").GetString());
        Assert.Equal("3q0=", payload.GetProperty("extbin").GetString());
        switch (kind) {
            case "missing":
                Assert.False(payload.TryGetProperty("data", out _));
                Assert.False(payload.TryGetProperty("data_base64", out _));
                break;
            case "json-null":
                Assert.Equal(JsonValueKind.Null, payload.GetProperty("data").ValueKind);
                break;
            case "empty-binary":
                Assert.Equal("", payload.GetProperty("data_base64").GetString());
                break;
            case "empty-text":
                Assert.Equal("", payload.GetProperty("data").GetString());
                break;
            case "nonempty-json":
                Assert.Equal("""{"k":  42}""", payload.GetProperty("data").GetRawText());
                break;
        }
    }

    private static Dictionary<string, string?> Metadata(string mode, string consent) => new() {
        ["cloudevents.binding"] = "http-webhooks",
        ["cloudevents.mode"] = mode,
        ["cloudevents.origin"] = Origin,
        ["cloudevents.consent"] = consent,
        ["cloudevents.requested_rate"] = "60",
        ["cloudevents.extensions"] = "extbool,extint,exturi,extbin",
    };

    private static async Task<DeliveryOutcome> SendAsync(ManagedPushHost host, PushNotification notification) {
        await using var scope = host.Services.CreateAsyncScope();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = Assert.IsType<PushExecuted>(await scope.ServiceProvider.GetRequiredService<IPushService>().SendAsync(notification, deadline.Token));
        return Assert.Single(result.Report.Outcomes);
    }

    private sealed record Call(HttpMethod Method, Dictionary<string, string[]> Headers, byte[] Body);

    private static (IHttpClientFactory Http, List<Call> Calls) CaptureReceiver() {
        var calls = new List<Call>();
        var http = ManagedPushHost.HttpFactory(async (request, token) => {
            byte[] body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(token);
            if (request.Options.TryGetValue(PushHttpHandler.BeforeSend, out var prepare)
             && await prepare(body, static () => { }, token) is { } denied) throw new PushHttpAdmissionException(denied);
            calls.Add(new(request.Method, request.Headers.ToDictionary(header => header.Key, header => header.Value.ToArray(), StringComparer.OrdinalIgnoreCase), body));
            var reply = new HttpResponseMessage(HttpStatusCode.Accepted);
            if (request.Method == HttpMethod.Options) {
                reply.Headers.Add("WebHook-Allowed-Origin", Origin);
                reply.Headers.Add("WebHook-Allowed-Rate", "60");
            }
            return reply;
        });
        return (http, calls);
    }

    private sealed class Projection : CloudEventProjection
    {
        public override CloudEvent Project(PushDelivery delivery) {
            var value = base.Project(delivery);
            return value with {
                Data = value.Type == "missing" ? new CloudData.Missing() : value.Data,
                Attributes = [.. value.Attributes, new("extbool", CloudAttributeKind.Boolean, "true"),
                    new("extint", CloudAttributeKind.Integer, "-42"), new("exturi", CloudAttributeKind.Uri, "https://schema.example.test/v1"),
                    new("extbin", CloudAttributeKind.Binary, "3q0=")],
            };
        }
    }
}
