using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Errors;
using Schemata.Push.Http.Integration.Tests.Fixtures;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Models;
using Xunit;

namespace Schemata.Push.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class HttpJsonCompositionShould
{
    [Theory]
    [InlineData("default", "provider", "binding_version", "error", "status", "details", "metadata")]
    [InlineData("before", "PROVIDER", "hostBinding", "hostError", "STATUS", "DETAILS", "METADATA")]
    [InlineData("after", "PROVIDER", "hostBinding", "hostError", "STATUS", "DETAILS", "METADATA")]
    public async Task MapHttp_Uses_Default_Or_Host_Json_For_Subscriptions_And_Validation_Errors(
        string registration, string provider, string bindingVersion, string envelope, string status, string details, string metadata
    ) {
        await using var root = new PushDispatchFactory();
        using var factory = root.WithWebHostBuilder(host => host.UseSetting("Test:PushJson", registration));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Owner", "users/alice");
        client.DefaultRequestHeaders.Add("X-Permissions", $"{PushPolicies.Create},{PushPolicies.Send}");

        var input = registration == "default"
            ? """{"provider":"fcm","provider_key":"not-public"}"""
            : """{"PROVIDER":"fcm","PROVIDER_KEY":"not-public"}""";
        using var create = await client.PostAsync("/v1/push/subscriptions", new StringContent(input, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
        Assert.Equal("fcm", created.RootElement.GetProperty(provider).GetString());
        Assert.NotEqual(System.Guid.Empty, created.RootElement.GetProperty(bindingVersion).GetGuid());
        Assert.False(created.RootElement.TryGetProperty("BINDING_VERSION", out _));
        Assert.False(created.RootElement.TryGetProperty(registration == "default" ? "provider_key" : "PROVIDER_KEY", out _));

        var notification = registration == "default"
            ? """
              {"id":"bad-mode","mode":"not-a-mode","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="},
               "target":{"kind":"broadcast"}}
              """
            : """
              {"ID":"bad-mode","MODE":"not-a-mode","CONTENT":{"CONTRACT":"push.bytes.v1","MEDIA_TYPE":"application/octet-stream","BYTES":"AQ=="},
               "TARGET":{"KIND":"broadcast"}}
              """;
        using var send = await client.PostAsync("/v1/push/subscriptions:send", new StringContent(notification, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, send.StatusCode);
        using var error = JsonDocument.Parse(await send.Content.ReadAsStringAsync());
        var failure = error.RootElement.GetProperty(envelope);
        Assert.Equal("INVALID_ARGUMENT", failure.GetProperty(status).GetString());
        var field = Assert.Single(failure.GetProperty(details).EnumerateArray(),
            detail => detail.TryGetProperty("@type", out var type) && type.GetString() == "type.googleapis.com/google.rpc.ErrorInfo");
        Assert.Equal("mode", field.GetProperty(metadata).GetProperty("field").GetString());
    }

    internal static void ConfigureJson(IServiceCollection services) {
        services.Configure<JsonOptions>(options => Customize(options.JsonSerializerOptions));
        services.Configure<JsonSerializerOptions>(Customize);

        static void Customize(JsonSerializerOptions json) {
            json.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseUpper;
            json.TypeInfoResolver = json.TypeInfoResolver!.WithAddedModifier(info => {
                if (info.Type == typeof(PushSubscriptionInfo)) {
                    info.Properties.Single(property => property.Name == "BINDING_VERSION").Name = "hostBinding";
                } else if (info.Type == typeof(ErrorResponse)) {
                    info.Properties.Single(property => property.Name == "ERROR").Name = "hostError";
                }
            });
        }
    }
}
