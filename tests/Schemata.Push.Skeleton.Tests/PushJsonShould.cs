using System;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Schemata.Push.Skeleton.Tests;

[Trait("Layer", "Unit")]
public sealed class PushJsonShould
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    [Theory]
    [InlineData(PushConstants.Content.Bytes, PushConstants.MediaTypes.OctetStream, "", "")]
    [InlineData(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "null", "bnVsbA==")]
    public void Preserve_Empty_Bytes_And_Json_Null_As_Distinct_Base64_Payloads(string contract, string mediaType, string value, string encoded) {
        var bytes = Encoding.UTF8.GetBytes(value);
        var content = PushContent.FromBytes(contract, mediaType, bytes);
        var wire = JsonSerializer.SerializeToElement(content, Json);
        Assert.Equal(encoded, wire.GetProperty("bytes").GetString());
        var restored = Assert.IsType<PushContent>(wire.Deserialize<PushContent>(Json));
        Assert.Equal((contract, mediaType), (restored.Contract, restored.MediaType));
        Assert.Equal(bytes, restored.Bytes.ToArray());
    }

    [Theory]
    [InlineData("""{"merchantId":"first","merchantId":null}""")]
    [InlineData("""{"merchantId":42}""")]
    public void Reject_Duplicate_Or_Non_String_Custom_Target_Parameters(string parameters) {
        var json = $$"""{"kind":"custom","custom_kind":"merchant","params":{{parameters}} }""";
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<PushTarget>(json, Json));
        Assert.StartsWith("Push target parameters must have unique keys and string or null values.", error.Message);
    }
}
