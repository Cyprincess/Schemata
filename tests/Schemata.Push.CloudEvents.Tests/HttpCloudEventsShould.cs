using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Schemata.Push.CloudEvents.Http;
using Schemata.Push.CloudEvents.Tests;
using Schemata.Push.Skeleton;
using Xunit;

namespace Schemata.Push.CloudEvents.Tests;

public sealed class HttpCloudEventsShould
{
    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Encode_Binary_Headers_And_Unwrapped_Payload() {
        var e = CloudEventFixtures.Event with {
            Attributes = [
                new("subject", CloudAttributeKind.String, "Euro € 😀%\""),
                new("encoded", CloudAttributeKind.UriReference, "/items/%2F1"),
            ],
        };
        var target = new CloudEventsHttpDestination(
            new Uri("https://receiver.example.test/orders"),
            CloudEventMode.Binary,
            new HashSet<string> { "encoded" });

        using var post = new HttpCloudEventRequest(new JsonCloudEventFormat()).Create(target, e);

        Assert.Equal(HttpMethod.Post, post.Method);
        Assert.Equal("https://receiver.example.test/orders", post.RequestUri!.AbsoluteUri);
        Assert.Equal("Euro%20%E2%82%AC%20%F0%9F%98%80%25%22", Assert.Single(post.Headers.GetValues("ce-subject")));
        Assert.Equal("/items/%252F1", Assert.Single(post.Headers.GetValues("ce-encoded")));
        Assert.Equal("/orders", Assert.Single(post.Headers.GetValues("ce-source")));
        Assert.Equal("1.0", Assert.Single(post.Headers.GetValues("ce-specversion")));
        Assert.Equal("e1", Assert.Single(post.Headers.GetValues("ce-id")));
        Assert.Equal("example.paid", Assert.Single(post.Headers.GetValues("ce-type")));
        Assert.False(post.Headers.Contains("ce-datacontenttype"));
        Assert.Equal("application/json", post.Content!.Headers.ContentType!.MediaType);
        Assert.Equal("{\"n\":1}"u8.ToArray(), await post.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Distinguish_Structured_Binary_Null_Absent_Data_And_Reject_Ambiguous_Binary_Media_Type() {
        var factory = new HttpCloudEventRequest(new JsonCloudEventFormat());
        var uri     = new Uri("https://receiver.example.test/orders");

        // Structured mode emits application/cloudevents+json with no ce-* headers.
        var structuredTarget = new CloudEventsHttpDestination(uri, CloudEventMode.Structured, new HashSet<string>());
        using (var post = factory.Create(structuredTarget, CloudEventFixtures.Event)) {
            Assert.Equal("application/cloudevents+json", post.Content!.Headers.ContentType!.MediaType);
            Assert.False(post.Headers.Contains("ce-id"));
            using var doc = JsonDocument.Parse(await post.Content.ReadAsByteArrayAsync());
            Assert.Equal("e1", doc.RootElement.GetProperty("id").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("data").GetProperty("n").GetInt32());
        }

        // Binary mode with explicit JSON null emits the four bytes "null".
        var binaryTarget = new CloudEventsHttpDestination(uri, CloudEventMode.Binary, new HashSet<string>());
        var nullEvent    = CloudEventFixtures.Event with { Data = new CloudData.Json("null"u8.ToArray()) };
        using (var post = factory.Create(binaryTarget, nullEvent)) {
            Assert.Equal("application/json", post.Content!.Headers.ContentType!.MediaType);
            Assert.Equal("null"u8.ToArray(), await post.Content.ReadAsByteArrayAsync());
        }

        // Binary mode with Missing data emits no payload body.
        var missingEvent = CloudEventFixtures.Event with { Data = new CloudData.Missing() };
        using (var post = factory.Create(binaryTarget, missingEvent)) {
            Assert.Null(post.Content);
            Assert.Equal("e1", Assert.Single(post.Headers.GetValues("ce-id")));
        }

        using (var post = factory.Create(binaryTarget, missingEvent with {
            Attributes = [new("datacontenttype", CloudAttributeKind.String, "text/xml")],
        })) {
            Assert.Equal("text/xml", post.Content!.Headers.ContentType?.MediaType);
            Assert.Empty(await post.Content.ReadAsByteArrayAsync());
            Assert.False(post.Headers.Contains("ce-datacontenttype"));
        }

        // Binary mode with explicit empty binary data emits an empty content body (distinct from Missing).
        var emptyBinaryEvent = CloudEventFixtures.Event with { Data = new CloudData.Binary(ReadOnlyMemory<byte>.Empty) };
        using (var post = factory.Create(binaryTarget, emptyBinaryEvent)) {
            Assert.NotNull(post.Content);
            Assert.Empty(await post.Content.ReadAsByteArrayAsync());
        }

        // Binary mode rejects application/cloudevents* payload media type to avoid misidentifying mode.
        var ambiguous = CloudEventFixtures.Event with {
            Attributes = [new("datacontenttype", CloudAttributeKind.String, "application/cloudevents+json")],
            Data       = new CloudData.Binary("{}"u8.ToArray()),
        };
        Assert.Throws<CloudEventFormatException>(() => {
            using var _ = factory.Create(binaryTarget, ambiguous);
        });
        Assert.Equal("cloudevents.unencodable_text", Assert.Throws<CloudEventFormatException>(() =>
            factory.Create(binaryTarget, CloudEventFixtures.Event with {
                Attributes = [new("datacontenttype", CloudAttributeKind.String, "text/plain; charset=us-ascii")],
                Data = new CloudData.Text("é"),
            })).Reason);
    }

}
