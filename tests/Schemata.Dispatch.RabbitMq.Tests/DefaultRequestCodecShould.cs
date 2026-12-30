using System;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Schemata.Dispatch.RabbitMq.Runtime;
using Xunit;

namespace Schemata.Dispatch.RabbitMq.Tests;

[Trait("Layer", "Unit")]
public sealed class DefaultRequestCodecShould
{
    [Fact]
    public void Write_Explicit_Nulls_In_Request_And_Response_Payloads() {
        var codec = new DefaultRequestCodec<Request, Reply>();

        var request = codec.EncodeRequest(new() { Optional = null, Required = null });
        var response = codec.EncodeResponse(new() { Optional = null, Required = null });

        Assert.Equal(JsonValueKind.Null, request.GetProperty("optional").ValueKind);
        Assert.Equal(JsonValueKind.Null, request.GetProperty("required").ValueKind);
        Assert.Equal(JsonValueKind.Null, response.GetProperty("optional").ValueKind);
        Assert.Equal(JsonValueKind.Null, response.GetProperty("required").ValueKind);
    }

    [Fact]
    public void Restore_The_Verified_Principal_Through_A_Structs_Interface_Setter() {
        var codec = new DefaultRequestCodec<Request, Reply>();
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "alice")], "Bearer"));
        var body = JsonSerializer.SerializeToElement(new { optional = "value", required = (string?)null, caller = "unverified" });

        var decoded = codec.DecodeRequest(body, principal);

        Assert.Same(principal, decoded.Principal);
        Assert.Equal("value", decoded.Optional);
        Assert.Null(decoded.Required);
        Assert.False(codec.EncodeRequest(decoded).TryGetProperty("caller", out _));
    }

    [Fact]
    public void Reject_A_Principal_Payload_Property_That_Does_Not_Implement_The_Caller_Contract() {
        var codec = new DefaultRequestCodec<MisleadingRequest, Reply>();
        var payload = new MisleadingRequest { Principal = new(new ClaimsIdentity("Bearer")) };

        var error = Assert.Throws<NotSupportedException>(() => codec.EncodeRequest(payload));

        Assert.Contains("Property 'principal'", error.Message, StringComparison.Ordinal);
    }

    private struct Request() : IRequest<Reply>, IRequestPrincipal
    {
        public string? Optional { get; init; } = "request-default";
        public required string? Required { get; init; }

        [JsonPropertyName("caller")]
        public ClaimsPrincipal? Principal { get; set; }
    }

    private sealed class Reply
    {
        public string? Optional { get; init; } = "reply-default";
        public required string? Required { get; init; }
    }

    private sealed class MisleadingRequest : IRequest<Reply>, IRequestPrincipal
    {
        public ClaimsPrincipal? Principal { get; init; }
        ClaimsPrincipal? IRequestPrincipal.Principal { get; set; }
    }
}
