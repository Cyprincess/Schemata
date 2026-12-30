using System;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Schemata.Push.CloudEvents.Tests;

[Trait("Layer", "Unit")]
public sealed class JsonCloudEventFormatShould
{
    private readonly JsonCloudEventFormat _format = new();

    [Theory]
    [InlineData("missing", "", "")]
    [InlineData("null", "data", "null")]
    [InlineData("bytes", "data_base64", "\"\"")]
    [InlineData("text", "data", "\"\"")]
    [InlineData("object", "data", "{\"n\":1}")]
    public void Encode_Data_Kind_Without_Stringifying(string kind, string property, string expected) {
        var e = CloudEventFixtures.Event;
        e = kind switch {
            "missing" => e with { Data = new CloudData.Missing() },
            "null"    => e with { Data = new CloudData.Json("null"u8.ToArray()) },
            "bytes"   => e with { Data = new CloudData.Binary(ReadOnlyMemory<byte>.Empty) },
            "text" => e with {
                Data       = new CloudData.Text(string.Empty),
                Attributes = [new("datacontenttype", CloudAttributeKind.String, "text/plain")],
            },
            _ => e,
        };

        Assert.Equal("application/cloudevents+json", _format.MediaType);

        using var wire = JsonDocument.Parse(_format.Encode(e));
        Assert.Equal("e1", wire.RootElement.GetProperty("id").GetString());
        Assert.Equal("1.0", wire.RootElement.GetProperty("specversion").GetString());
        Assert.Equal("/orders", wire.RootElement.GetProperty("source").GetString());
        Assert.Equal("example.paid", wire.RootElement.GetProperty("type").GetString());

        if (property.Length == 0) {
            Assert.False(wire.RootElement.TryGetProperty("data", out _));
            Assert.False(wire.RootElement.TryGetProperty("data_base64", out _));
        } else {
            Assert.Equal(expected, wire.RootElement.GetProperty(property).GetRawText());
            Assert.False(wire.RootElement.TryGetProperty(property == "data" ? "data_base64" : "data", out _));
        }

        if (kind is "null" or "object") {
            Assert.False(wire.RootElement.TryGetProperty("datacontenttype", out _));
        }
    }

    [Fact]
    public void Preserve_Whitespace_Original_Escapes_And_Non_Ascii_In_Native_Json_Data() {
        var rawJson = " { \"escaped\": \"\\u00e9\", \"utf8\": \"é\", \"n\": 1 } "u8.ToArray();
        var e       = CloudEventFixtures.Event with { Data = new CloudData.Json(rawJson) };

        var wireUtf8 = Encoding.UTF8.GetString(_format.Encode(e).Span);

        Assert.Contains("\"data\": { \"escaped\": \"\\u00e9\", \"utf8\": \"é\", \"n\": 1 } ", wireUtf8, StringComparison.Ordinal);

        var paddedNull = CloudEventFixtures.Event with { Data = new CloudData.Json(" \tnull\n"u8.ToArray()) };
        var nullWire   = _format.Encode(paddedNull);
        using var doc  = JsonDocument.Parse(nullWire);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("data").ValueKind);
    }

    [Fact]
    public void Encode_Spec_3_2_Json_Xml_And_Binary_Vectors_And_Typed_Top_Level_Attributes() {
        var jsonEvent = new CloudEvent(
            "A234-1234-1234",
            "https://github.com/cloudevents/spec/pull",
            "com.example.someevent",
            [
                new("datacontenttype", CloudAttributeKind.String, "application/json"),
                new("subject", CloudAttributeKind.String, "123"),
                new("time", CloudAttributeKind.Timestamp, "2018-04-05T17:31:00Z"),
                new("comexampleextension1", CloudAttributeKind.String, "value"),
                new("flag", CloudAttributeKind.Boolean, "true"),
                new("count", CloudAttributeKind.Integer, "42"),
                new("binext", CloudAttributeKind.Binary, "AAE="),
                new("refext", CloudAttributeKind.UriReference, "../items/1"),
                new("dataschema", CloudAttributeKind.Uri, "https://schemas.example.test/order.json"),
            ],
            new CloudData.Json("{\"appinfoA\":\"abc\",\"appinfoB\":123,\"appinfoC\":true}"u8.ToArray()));

        using (var doc = JsonDocument.Parse(_format.Encode(jsonEvent))) {
            var root = doc.RootElement;
            Assert.Equal("application/json", root.GetProperty("datacontenttype").GetString());
            Assert.Equal(JsonValueKind.True, root.GetProperty("flag").ValueKind);
            Assert.Equal(42, root.GetProperty("count").GetInt32());
            Assert.Equal("AAE=", root.GetProperty("binext").GetString());
            Assert.Equal("../items/1", root.GetProperty("refext").GetString());
            Assert.Equal("https://schemas.example.test/order.json", root.GetProperty("dataschema").GetString());
            Assert.Equal("abc", root.GetProperty("data").GetProperty("appinfoA").GetString());
            Assert.Equal(123, root.GetProperty("data").GetProperty("appinfoB").GetInt32());
            Assert.True(root.GetProperty("data").GetProperty("appinfoC").GetBoolean());
        }

        var xmlEvent = new CloudEvent(
            "B234-1234-1234",
            "https://github.com/cloudevents/spec/pull",
            "com.example.someevent",
            [
                new("datacontenttype", CloudAttributeKind.String, "text/xml"),
            ],
            new CloudData.Text("<much wow=\"xml\"/>"));

        var xmlBytes = _format.Encode(xmlEvent);
        Assert.Contains("<much wow=\\\"xml\\\"/>", Encoding.UTF8.GetString(xmlBytes.Span), StringComparison.Ordinal);
        using (var doc = JsonDocument.Parse(xmlBytes)) {
            Assert.Equal("text/xml", doc.RootElement.GetProperty("datacontenttype").GetString());
            Assert.Equal("<much wow=\"xml\"/>", doc.RootElement.GetProperty("data").GetString());
            Assert.False(doc.RootElement.TryGetProperty("data_base64", out _));
        }

        var binEvent = CloudEventFixtures.Event with {
            Attributes = [new("datacontenttype", CloudAttributeKind.String, "application/octet-stream")],
            Data       = new CloudData.Binary(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }),
        };
        using (var doc = JsonDocument.Parse(_format.Encode(binEvent))) {
            Assert.Equal("3q2+7w==", doc.RootElement.GetProperty("data_base64").GetString());
            Assert.False(doc.RootElement.TryGetProperty("data", out _));
        }

        var jsonDeclaredBin = CloudEventFixtures.Event with {
            Attributes = [new("datacontenttype", CloudAttributeKind.String, "application/json")],
            Data       = new CloudData.Binary(new byte[] { 0x01, 0x02 }),
        };
        using (var doc = JsonDocument.Parse(_format.Encode(jsonDeclaredBin))) {
            Assert.Equal("AQI=", doc.RootElement.GetProperty("data_base64").GetString());
            Assert.False(doc.RootElement.TryGetProperty("data", out _));
        }
    }

    [Theory]
    [InlineData("2018-04-05T17:31:00Z", true)]
    [InlineData("2018-04-05T17:31:00.1234567+02:00", true)]
    [InlineData("1990-12-31T12:00:60Z", false)]
    [InlineData("2018-04-05T17:31:00.123456789+15:00", false)]
    [InlineData("2018-04-05T17:31:00", false)]
    [InlineData("2018-02-29T17:31:00Z", false)]
    public void Preserve_Representable_Time_On_The_Wire_And_Reject_Invalid_Time(string time, bool valid) {
        var value = CloudEventFixtures.Event with { Attributes = [new("time", CloudAttributeKind.Timestamp, time)] };
        if (!valid) {
            var error = Assert.Throws<CloudEventFormatException>(() => _format.Encode(value));
            Assert.Equal("cloudevents.invalid_time", error.Reason);
            return;
        }

        using var json = JsonDocument.Parse(_format.Encode(value));
        Assert.Equal(time, json.RootElement.GetProperty("time").GetString());
    }

    [Theory]
    [InlineData("/orders#draft")]
    [InlineData("../orders#draft/next?view=full")]
    [InlineData("//[2001:db8::1]:8443/orders#draft")]
    [InlineData("?view=full#draft")]
    [InlineData("#draft")]
    [InlineData("https://example.test/orders#draft")]
    [InlineData("urn:orders:paid#draft%23rev")]
    public void Allow_Fragment_In_Reference_But_Only_Encoded_Fragment_In_Absolute_Uri(string source) {
        var value = CloudEventFixtures.Event with {
            Source = source,
            Attributes = [new("dataschema", CloudAttributeKind.Uri, "https://example.test/a%23b")],
        };
        using var json = JsonDocument.Parse(_format.Encode(value));
        Assert.Equal(source, json.RootElement.GetProperty("source").GetString());
        Assert.Equal("https://example.test/a%23b", json.RootElement.GetProperty("dataschema").GetString());
        var error = Assert.Throws<CloudEventFormatException>(() => _format.Encode(value with {
            Attributes = [new("dataschema", CloudAttributeKind.Uri, "https://example.test/a#b")],
        }));
        Assert.Equal("cloudevents.invalid_dataschema", error.Reason);
    }

    [Theory]
    [InlineData("x://billing/orders")]
    [InlineData("x:/billing/orders")]
    [InlineData("ex:billing/orders")]
    [InlineData("billing+v1://billing/orders")]
    public void Preserve_Scheme_Qualified_Identifiers_In_Json(string identifier) {
        var source = identifier + "#draft";
        var schema = identifier + "?version=1%23stable";
        var value = CloudEventFixtures.Event with {
            Source = source,
            Attributes = [new("dataschema", CloudAttributeKind.Uri, schema)],
        };
        using var json = JsonDocument.Parse(_format.Encode(value));
        Assert.Equal(source, json.RootElement.GetProperty("source").GetString());
        Assert.Equal(schema, json.RootElement.GetProperty("dataschema").GetString());
    }

    [Theory]
    [InlineData("https://[2001:db8::1/orders#draft")]
    [InlineData("https://example.test:invalid/orders#draft")]
    [InlineData("ht tp://example.test/orders")]
    [InlineData("orders\\paid#draft")]
    public void Reject_Malformed_URI_References(string source) {
        var error = Assert.Throws<CloudEventFormatException>(() => _format.Encode(CloudEventFixtures.Event with { Source = source }));
        Assert.Equal("cloudevents.invalid_source", error.Reason);
    }

    [Theory]
    [InlineData("reserved-id", "cloudevents.reserved_attribute")]
    [InlineData("reserved-data", "cloudevents.reserved_attribute")]
    [InlineData("out-of-range", "cloudevents.invalid_integer")]
    [InlineData("noncharacter-fdd0", "cloudevents.invalid_string")]
    [InlineData("noncharacter-ffff", "cloudevents.invalid_string")]
    [InlineData("unpaired-surrogate", "cloudevents.invalid_string")]
    [InlineData("control-character", "cloudevents.invalid_string")]
    [InlineData("relative-schema", "cloudevents.invalid_dataschema")]
    [InlineData("text-without-media-type", "cloudevents.text_requires_non_json_media_type")]
    [InlineData("text-with-json-media-type", "cloudevents.text_requires_non_json_media_type")]
    public void Reject_Invalid_Core_Attributes_And_Text_Data(string scenario, string reason) {
        var value = CloudEventFixtures.Event;
        value = scenario switch {
            "reserved-id" => value with { Attributes = [new("id", CloudAttributeKind.String, "duplicate")] },
            "reserved-data" => value with { Attributes = [new("data", CloudAttributeKind.String, "reserved")] },
            "out-of-range" => value with { Attributes = [new("count", CloudAttributeKind.Integer, "2147483648")] },
            "noncharacter-fdd0" => value with { Attributes = [new("label", CloudAttributeKind.String, "ok\uFDD0")] },
            "noncharacter-ffff" => value with { Attributes = [new("label", CloudAttributeKind.String, "ok\uFFFF")] },
            "unpaired-surrogate" => value with { Attributes = [new("label", CloudAttributeKind.String, "\uD800")] },
            "control-character" => value with { Attributes = [new("label", CloudAttributeKind.String, "line\nbreak")] },
            "relative-schema" => value with { Attributes = [new("dataschema", CloudAttributeKind.Uri, "/relative/schema")] },
            "text-with-json-media-type" => value with {
                Data = new CloudData.Text("hi"),
                Attributes = [new("datacontenttype", CloudAttributeKind.String, "application/vnd.example+json")],
            },
            "text-without-media-type" => value with { Data = new CloudData.Text("hi") },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };
        var error = Assert.Throws<CloudEventFormatException>(() => _format.Encode(value));
        Assert.Equal(reason, error.Reason);
    }

    [Theory]
    [InlineData("7B22FF223A317D")]
    [InlineData("7B2261223A22FF227D")]
    [InlineData("6E756C6C2074727565")]
    public void Reject_Malformed_Json_Or_Invalid_Utf8_Without_Encoding_Replacements(string hex) {
        var value = CloudEventFixtures.Event with { Data = new CloudData.Json(Convert.FromHexString(hex)) };
        var error = Assert.Throws<CloudEventFormatException>(() => _format.Encode(value));
        Assert.Equal("cloudevents.invalid_json_data", error.Reason);
    }
}
