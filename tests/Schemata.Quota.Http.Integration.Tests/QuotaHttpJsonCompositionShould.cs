using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Core.Features;
using Schemata.Quota.Http.Features;
using Schemata.Transport.Http.Features;
using Xunit;

namespace Schemata.Quota.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class QuotaHttpJsonCompositionShould
{
    [Fact]
    public void Quota_Http_Relies_On_Json_Serializer_Feature_Instead_Of_Registering_Json_Options() {
        var standalone = new ServiceCollection();
        standalone.AddSchemataQuotaHttp();
        using var standaloneProvider = standalone.BuildServiceProvider();
        var standaloneSerializer = standaloneProvider.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        var standaloneMvc = standaloneProvider.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        Assert.Null(standaloneSerializer.PropertyNamingPolicy);
        Assert.NotEqual(JsonNamingPolicy.SnakeCaseLower, standaloneMvc.PropertyNamingPolicy);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        var hasSerializerFeature = false;
        builder.UseSchemata(schema => {
            schema.UseQuotaAccounting().MapHttp();
            hasSerializerFeature = schema.HasFeature<SchemataQuotaHttpFeature>()
                                && schema.HasFeature<SchemataTransportHttpFeature>()
                                && schema.HasFeature<SchemataJsonSerializerFeature>();
        });
        Assert.True(hasSerializerFeature);
        using var featureProvider = builder.Services.BuildServiceProvider();
        var featureMvc = featureProvider.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        Assert.Equal(JsonNamingPolicy.SnakeCaseLower, featureMvc.PropertyNamingPolicy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Honor_Host_Json_Options_When_Quota_Http_Feature_Is_Registered(bool configureFirst) {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        if (configureFirst) {
            builder.Services.Configure<JsonOptions>(o => o.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseUpper);
        }

        builder.UseSchemata(schema => schema.UseQuotaAccounting().MapHttp());

        if (!configureFirst) {
            builder.Services.Configure<JsonOptions>(o => o.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseUpper);
        }

        using var provider = builder.Services.BuildServiceProvider();
        var mvc = provider.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        Assert.Equal(JsonNamingPolicy.SnakeCaseUpper, mvc.PropertyNamingPolicy);
    }
}
