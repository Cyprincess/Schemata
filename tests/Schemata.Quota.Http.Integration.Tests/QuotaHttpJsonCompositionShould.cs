using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Errors;
using Schemata.Quota.Http.Integration.Tests.Fixtures;
using Schemata.Quota.Http.Models;
using Schemata.Quota.Skeleton.Control;
using Xunit;

namespace Schemata.Quota.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class QuotaHttpJsonCompositionShould
{
    [Theory]
    [InlineData("default", "operation_id", "state", "accounts", "reserved", "error", "status")]
    [InlineData("before", "hostOperation", "STATE", "ACCOUNTS", "RESERVED", "hostError", "STATUS")]
    [InlineData("after", "hostOperation", "STATE", "ACCOUNTS", "RESERVED", "hostError", "STATUS")]
    public async Task Quota_Uses_The_Default_Or_Custom_Json_Policy(
        string registration, string operation, string state, string accounts, string reserved, string errorName, string status
    ) {
        await using var root = new QuotaDispatchFactory();
        using var factory = root.WithWebHostBuilder(host => host.UseSetting("Test:QuotaJson", registration));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Subject", "alice");
        client.DefaultRequestHeaders.Add("X-Permissions", $"{QuotaPolicies.Reserve},{QuotaPolicies.Ledger}");

        const string input = """
            { "OPERATION_ID": "host-json", "CHARGES": [{ "POLICY": {
                "NAME": "requests", "VERSION": 1, "ALGORITHM": "fixed-window",
                "LIMIT": 10, "PERIOD": "00:01:00", "BURST": 10
              }, "METRIC": "calls", "AMOUNT": 2 }] }
            """;
        var payload = registration == "default" ? input.ToLowerInvariant() : input;
        using var response = await client.PostAsync("/v1/quota:reserve", new StringContent(payload, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var reservation = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("host-json", reservation.RootElement.GetProperty(operation).GetString());
        Assert.False(reservation.RootElement.TryGetProperty("OPERATION_ID", out _));
        Assert.Equal("pending", reservation.RootElement.GetProperty(state).GetString());
        var account = Assert.Single(reservation.RootElement.GetProperty(accounts).EnumerateArray());
        var balance = account.GetProperty(reserved);
        Assert.Equal(registration == "default" ? "2" : "host:2", balance.GetString());

        using var invalid = await client.GetAsync("/v1/quota/ledger?after_create_time=2026-07-01T00:00:00Z");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var error = JsonDocument.Parse(await invalid.Content.ReadAsStringAsync());
        Assert.Equal("INVALID_ARGUMENT", error.RootElement.GetProperty(errorName).GetProperty(status).GetString());
    }

    internal static void ConfigureJson(IServiceCollection services) {
        services.Configure<JsonOptions>(options => Customize(options.JsonSerializerOptions));
        services.Configure<JsonSerializerOptions>(Customize);

        static void Customize(JsonSerializerOptions json) {
            json.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseUpper;
            json.Converters.Add(new HostLongConverter());
            var resolver = new DefaultJsonTypeInfoResolver();
            resolver.Modifiers.Add(info => {
                if (info.Type == typeof(QuotaReservationResponse)) {
                    info.Properties.Single(property => property.Name == "OPERATION_ID").Name = "hostOperation";
                } else if (info.Type == typeof(ErrorResponse)) {
                    info.Properties.Single(property => property.Name == "ERROR").Name = "hostError";
                }
            });
            json.TypeInfoResolver = resolver;
        }
    }

    private sealed class HostLongConverter : JsonConverter<long>
    {
        public override long Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.GetInt64();

        public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options) =>
            writer.WriteStringValue(FormattableString.Invariant($"host:{value}"));
    }
}
