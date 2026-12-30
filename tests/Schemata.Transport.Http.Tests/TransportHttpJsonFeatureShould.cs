using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Core.Features;
using Schemata.Transport.Http.Features;
using Xunit;

namespace Schemata.Transport.Http.Tests;

[Trait("Layer", "Integration")]
public sealed class TransportHttpJsonFeatureShould
{
    [Fact]
    public void Depend_On_SchemataJsonSerializerFeature_And_Apply_Traits() {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        var hasSerializerFeature = false;

        builder.UseSchemata(schema => {
            schema.AddFeature<SchemataTransportHttpFeature>();
            hasSerializerFeature = schema.HasFeature<SchemataJsonSerializerFeature>();
        });

        Assert.True(hasSerializerFeature);

        using var provider = builder.Services.BuildServiceProvider();
        var mvc = provider.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        var json = JsonSerializer.Serialize(new SampleResource {
            Name = "alpha",
            CanonicalName = "samples/alpha",
            EntityTag = "W/\"1\"",
            Sequence = 42L,
        }, mvc);

        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.TryGetProperty("canonical_name", out _));
        Assert.Equal("samples/alpha", doc.RootElement.GetProperty("name").GetString());
        Assert.Equal("W/\"1\"", doc.RootElement.GetProperty("etag").GetString());
        Assert.Equal("42", doc.RootElement.GetProperty("sequence").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Honor_Host_Json_Configuration_Before_And_After_Transport_Feature(bool configureFirst) {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });

        if (configureFirst) {
            ConfigureHost(builder.Services);
        }

        builder.UseSchemata(schema => schema.AddFeature<SchemataTransportHttpFeature>());

        if (!configureFirst) {
            ConfigureHost(builder.Services);
        }

        using var provider = builder.Services.BuildServiceProvider();
        var mvc = provider.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        var json = JsonSerializer.Serialize(new SampleResource {
            Name = "alpha",
            CanonicalName = "samples/alpha",
            EntityTag = "W/\"1\"",
            Sequence = 42L,
            Tags = new() { ["SampleKey"] = 3 },
        }, mvc);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("samples/alpha", doc.RootElement.GetProperty("NAME").GetString());
        Assert.Equal("W/\"1\"", doc.RootElement.GetProperty("ETAG").GetString());
        Assert.Equal("host-42", doc.RootElement.GetProperty("renamed_seq").GetString());
        Assert.Equal(3, doc.RootElement.GetProperty("TAGS").GetProperty("sample_key").GetInt32());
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

    private sealed class SampleResource : ICanonicalName, IFreshness
    {
        public string? Name { get; set; }

        public string? CanonicalName { get; set; }

        public string? EntityTag { get; set; }

        public long Sequence { get; set; }

        public Dictionary<string, int>? Tags { get; set; }
    }
}
