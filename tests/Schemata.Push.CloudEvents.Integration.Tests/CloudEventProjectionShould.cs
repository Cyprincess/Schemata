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
using Schemata.Push.Foundation;
using Schemata.Push.Skeleton;
using Schemata.Push.Tests.Fixtures;
using Xunit;

namespace Schemata.Push.CloudEvents.Integration.Tests;

public sealed class CloudEventProjectionShould
{
    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData("allow", null)]
    [InlineData("mapped-source", null)]
    [InlineData("duplicate", "cloudevents.duplicate_attribute")]
    [InlineData("invalid-name", "cloudevents.invalid_attribute_name")]
    [InlineData("invalid-value", "cloudevents.invalid_boolean")]
    [InlineData("invalid-integer", "cloudevents.invalid_integer")]
    [InlineData("invalid-binary", "cloudevents.invalid_binary")]
    [InlineData("missing-source", "cloudevents.missing_source")]
    [InlineData("missing-type", "cloudevents.missing_type")]
    [InlineData("invalid-text", "cloudevents.invalid_text_data")]
    public async Task Validate_The_Whole_Projection_Before_Sending_Only_Allowed_Attributes(string scenario, string? reason) {
        var calls = 0;
        var http = ManagedPushHost.HttpFactory(async (request, ct) => {
            Interlocked.Increment(ref calls);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
            var root = json.RootElement;
            Assert.Equal("order-22", root.GetProperty("id").GetString());
            Assert.Equal("/billing", root.GetProperty("source").GetString());
            Assert.Equal("arbitrary-value", root.GetProperty("sequencetype").GetString());
            Assert.False(root.TryGetProperty("private", out _));
            Assert.False(root.TryGetProperty("data", out _));
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });

        await using var app = await ManagedPushHost.StartAsync(schema => schema.UsePush().AddCloudEvents().UseHttp(), services => {
            services.AddSingleton(http);
            if (scenario is not ("missing-source" or "missing-type" or "invalid-text")) {
                services.AddScoped<CloudEventProjection>(_ => new TestProjection(scenario));
            }
        });
        var endpoint = await app.EnrollAsync(CloudEventsConstants.Provider, "orders", "https://receiver.example.test/orders", new() {
            [CloudEventsConstants.RegistrationBinding] = CloudEventsConstants.Bindings.Http,
            [CloudEventsConstants.RegistrationExtensions] = "sequencetype",
        });
        await using var scope = app.Services.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();
        var content = scenario == "invalid-text"
            ? PushContent.FromBytes(PushConstants.Content.Text, "text/plain; charset=utf-8", [0xff])
            : PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "null"u8);
        var result = Assert.IsType<PushExecuted>(await push.SendAsync(new PushNotification(
            "order-22", content,
            new FixedTarget([new(endpoint.Reference, endpoint.Version)], scenario == "missing-type" ? null : "orders.paid"), PushOptions.Default,
            Source: scenario is "missing-source" or "mapped-source" ? null : "/billing")));
        var outcome = Assert.Single(result.Report.Outcomes);
        if (reason is null) {
            Assert.Equal(TransportStatus.Accepted, outcome.Result.Status);
            Assert.Equal(1, calls);
        } else {
            Assert.Equal(reason, Assert.IsType<PushNotSent>(outcome.Result).Reason);
            Assert.Null(outcome.Attempt);
            Assert.Null(outcome.StartedAt);
            Assert.Equal(0, calls);
        }
    }

    private sealed class TestProjection(string scenario) : CloudEventProjection
    {
        public override CloudEvent Project(PushDelivery delivery) {
            var value = base.Project(delivery with { Source = delivery.Source ?? "/billing" }) with { Data = new CloudData.Missing() };
            return scenario switch {
                "duplicate" => value with { Attributes = [new("duplicate", CloudAttributeKind.String, "first"), new("duplicate", CloudAttributeKind.String, "last")] },
                "invalid-name" => value with { Attributes = [new("Invalid-Name", CloudAttributeKind.String, "bad")] },
                "invalid-value" => value with { Attributes = [new("flag", CloudAttributeKind.Boolean, "True")] },
                "invalid-integer" => value with { Attributes = [new("count", CloudAttributeKind.Integer, "01")] },
                "invalid-binary" => value with { Attributes = [new("bytes", CloudAttributeKind.Binary, "AAE=    ")] },
                _ => value with { Attributes = [new("sequencetype", CloudAttributeKind.String, "arbitrary-value"), new("private", CloudAttributeKind.String, "hide")] },
            };
        }
    }
}
