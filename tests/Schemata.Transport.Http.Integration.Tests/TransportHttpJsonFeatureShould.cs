using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Transport.Http.Features;
using Xunit;

namespace Schemata.Transport.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class TransportHttpJsonFeatureShould
{
    [Fact]
    public async Task Apply_Canonical_Resource_Wire_Traits_With_Only_The_Transport_Feature_Enabled() {
        using var doc = await ReadResource(null);
        Assert.False(doc.RootElement.TryGetProperty("canonical_name", out _));
        Assert.Equal("samples/alpha", doc.RootElement.GetProperty("name").GetString());
        Assert.Equal("W/\"1\"", doc.RootElement.GetProperty("etag").GetString());
        Assert.Equal("42", doc.RootElement.GetProperty("sequence").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Honor_Host_Json_Configuration_Before_And_After_Transport_Feature(bool configureFirst) {
        using var doc = await ReadResource(configureFirst);
        Assert.Equal("samples/alpha", doc.RootElement.GetProperty("NAME").GetString());
        Assert.Equal("W/\"1\"", doc.RootElement.GetProperty("ETAG").GetString());
        Assert.Equal("host-42", doc.RootElement.GetProperty("renamed_seq").GetString());
        Assert.Equal(3, doc.RootElement.GetProperty("TAGS").GetProperty("sample_key").GetInt32());
    }

    private static async Task<JsonDocument> ReadResource(bool? configureFirst) {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions {
            EnvironmentName = "Testing", ContentRootPath = AppContext.BaseDirectory,
        });
        builder.WebHost.UseTestServer();
        if (configureFirst == true) ConfigureHost(builder.Services);
        builder.UseSchemata(schema => schema.AddFeature<SchemataTransportHttpFeature>());
        if (configureFirst == false) ConfigureHost(builder.Services);
        builder.Services.AddControllers().AddApplicationPart(typeof(SampleResourceController).Assembly);

        await using var app = builder.Build();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/SampleResource/Read");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static void ConfigureHost(IServiceCollection services) {
        services.Configure<JsonOptions>(o => Customize(o.JsonSerializerOptions));
        services.Configure<JsonSerializerOptions>(Customize);

        static void Customize(JsonSerializerOptions options) {
            options.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseUpper;
            options.Converters.Add(new HostLongConverter());
            var resolver = new DefaultJsonTypeInfoResolver();
            resolver.Modifiers.Add(info => {
                if (info.Type == typeof(SampleResource)) {
                    info.Properties.Single(p => p.Name == "SEQUENCE").Name = "renamed_seq";
                }
            });
            options.TypeInfoResolver = resolver;
        }
    }

    private sealed class HostLongConverter : JsonConverter<long>
    {
        public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetInt64();

        public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options) => writer.WriteStringValue($"host-{value}");
    }

    internal sealed class SampleResource : ICanonicalName, IFreshness
    {
        public string? Name { get; set; }

        public string? CanonicalName { get; set; }

        public string? EntityTag { get; set; }

        public long Sequence { get; set; }

        public Dictionary<string, int>? Tags { get; set; }
    }
}

public sealed class SampleResourceController : ControllerBase
{
    public IActionResult Read() => Ok(new TransportHttpJsonFeatureShould.SampleResource {
        Name = "alpha",
        CanonicalName = "samples/alpha",
        EntityTag = "W/\"1\"",
        Sequence = 42L,
        Tags = new() { ["SampleKey"] = 3 },
    });
}
