using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Exceptions;
using Schemata.Core.Features;
using Schemata.Push.Http.Features;
using Schemata.Transport.Http.Features;
using Xunit;

namespace Schemata.Push.Http.Integration.Tests;

[Trait("Category", "Integration")]
public class HttpJsonCompositionShould
{
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    public async Task Honor_Host_Mvc_And_Error_Json_When_Http_Domains_Are_Added(bool quota, bool push, bool configureFirst) {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        if (configureFirst) {
            ConfigureJson(builder.Services);
        }

        builder.UseSchemata(schema => schema.AddFeature<SchemataTransportHttpFeature>());
        if (quota) {
            builder.Services.AddSchemataQuotaHttp();
        }
        if (push) {
            builder.Services.AddSchemataPushHttp();
        }
        if (!configureFirst) {
            ConfigureJson(builder.Services);
        }
        builder.Services.AddControllers().AddApplicationPart(typeof(HttpJsonProbeController).Assembly);

        await using var app = builder.Build();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var success = await client.GetAsync("/json-probe");
        Assert.Equal(HttpStatusCode.OK, success.StatusCode);
        using var body = await JsonDocument.ParseAsync(await success.Content.ReadAsStreamAsync());
        Assert.Equal("host-long", body.RootElement.GetProperty("renamed").GetString());
        Assert.Equal("value", body.RootElement.GetProperty("HOST_LABEL").GetString());
        Assert.Equal(3, body.RootElement.GetProperty("HOST_VALUES").GetProperty("sample_key").GetInt32());

        using var rejection = await client.GetAsync("/json-probe/error");
        Assert.Equal(HttpStatusCode.BadRequest, rejection.StatusCode);
        using var error = await JsonDocument.ParseAsync(await rejection.Content.ReadAsStreamAsync());
        var details = error.RootElement.GetProperty("hostEnvelope");
        Assert.Equal("INVALID_ARGUMENT", details.GetProperty("STATUS").GetString());
    }

    [Fact]
    public void Push_Http_Relies_On_Json_Serializer_Feature_Instead_Of_Registering_Json_Options() {
        var standalone = new ServiceCollection();
        standalone.AddSchemataPushHttp();
        using var standaloneProvider = standalone.BuildServiceProvider();
        var standaloneSerializer = standaloneProvider.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        var standaloneMvc = standaloneProvider.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        Assert.Null(standaloneSerializer.PropertyNamingPolicy);
        Assert.NotEqual(JsonNamingPolicy.SnakeCaseLower, standaloneMvc.PropertyNamingPolicy);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        var hasSerializerFeature = false;
        builder.UseSchemata(schema => {
            schema.UsePush().MapHttp();
            hasSerializerFeature = schema.HasFeature<SchemataPushHttpFeature>()
                                && schema.HasFeature<SchemataTransportHttpFeature>()
                                && schema.HasFeature<SchemataJsonSerializerFeature>();
        });
        Assert.True(hasSerializerFeature);
        using var featureProvider = builder.Services.BuildServiceProvider();
        var featureMvc = featureProvider.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        Assert.Equal(JsonNamingPolicy.SnakeCaseLower, featureMvc.PropertyNamingPolicy);
    }

    private static void ConfigureJson(IServiceCollection services) {
        services.Configure<JsonOptions>(o => Customize(o.JsonSerializerOptions));
        services.Configure<JsonSerializerOptions>(Customize);

        static void Customize(JsonSerializerOptions json) {
            json.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseUpper;
            json.Converters.Add(new ProbeLongConverter());
            var resolver = new DefaultJsonTypeInfoResolver();
            resolver.Modifiers.Add(info => {
                if (info.Type == typeof(HttpJsonProbeController.Payload)) {
                    info.Properties.Single(p => p.Name == "HOST_NUMBER").Name = "renamed";
                } else if (info.Type == typeof(Schemata.Abstractions.Errors.ErrorResponse)) {
                    info.Properties.Single(p => p.Name == "ERROR").Name = "hostEnvelope";
                }
            });
            json.TypeInfoResolver = resolver;
        }
    }

    private sealed class ProbeLongConverter : JsonConverter<long>
    {
        public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetInt64();

        public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options) => writer.WriteStringValue("host-long");
    }
}

[Route("/json-probe")]
public sealed class HttpJsonProbeController : ControllerBase
{
    [HttpGet]
    public Payload Get() => new(42, "value", new() { ["SampleKey"] = 3 });

    [HttpGet("error")]
    public IActionResult Error() => throw new SchemataException(400, "INVALID_ARGUMENT", "Probe error.");

    public sealed record Payload(long HostNumber, string HostLabel, Dictionary<string, int> HostValues);
}
