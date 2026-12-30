using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Errors;
using Xunit;

namespace Schemata.Core.Integration.Tests;

public class ErrorDetailPolymorphismShould
{
    private static WebApplication CreateHost() {
        var builder = WebApplication.CreateBuilder();
        builder.UseSchemata(schema => schema.UseJsonSerializer());

        return builder.Build();
    }

    private static ErrorResponse Response(string reason) {
        return new() {
            Error = new() {
                Code    = 412,
                Message = "The request cannot be executed in the current system state.",
                Status  = "FAILED_PRECONDITION",
                Details = [new ErrorInfoDetail { Reason = reason, Domain = "loop" }],
            },
        };
    }

    [Fact]
    public async Task Serialize_ErrorInfoDetail_EmitsReasonAndDiscriminator() {
        await using var host = CreateHost();
        var options = host.Services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;

        var json = JsonSerializer.Serialize(Response("TICKET_ALREADY_OPEN"), options);

        using var document = JsonDocument.Parse(json);
        var detail = Assert.Single(document.RootElement.GetProperty("error").GetProperty("details").EnumerateArray());
        Assert.Equal("type.googleapis.com/google.rpc.ErrorInfo", detail.GetProperty("@type").GetString());
        Assert.Equal("TICKET_ALREADY_OPEN", detail.GetProperty("reason").GetString());
        Assert.Equal("loop", detail.GetProperty("domain").GetString());
    }

    [Fact]
    public async Task RoundTrip_ErrorInfoDetail_PreservesConcreteTypeAndReason() {
        await using var host = CreateHost();
        var options = host.Services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;

        var json  = JsonSerializer.Serialize(Response("TICKET_ALREADY_OPEN"), options);
        var round = JsonSerializer.Deserialize<ErrorResponse>(json, options);

        Assert.NotNull(round);
        var body = round.Error;
        Assert.NotNull(body);
        var details = body.Details;
        Assert.NotNull(details);
        var detail = Assert.Single(details);
        var info   = Assert.IsType<ErrorInfoDetail>(detail);
        Assert.Equal("TICKET_ALREADY_OPEN", info.Reason);
        Assert.Equal("loop", info.Domain);
    }
}
