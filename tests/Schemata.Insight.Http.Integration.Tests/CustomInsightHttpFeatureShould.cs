using System.Linq;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Insight.Foundation;
using Microsoft.Extensions.Configuration;
using Schemata.Core;
using Schemata.Insight.Foundation.Features;
using Schemata.Insight.Http.Features;
using Schemata.Insight.Skeleton.Entities;
using Xunit;

namespace Schemata.Insight.Http.Integration.Tests;

/// <summary>
///     Proves <c>MapHttp()</c> installs the HTTP feature closed on the source entity the Insight
///     entry selected.
/// </summary>
public sealed class CustomInsightHttpFeatureShould
{
    [Fact]
    public void MapHttp_Closes_The_Transport_On_The_Selected_Source() {
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseInsight<TransportSource>().MapHttp();

        Assert.True(builder.HasFeature<SchemataInsightHttpFeature<TransportSource>>());
        Assert.True(builder.HasFeature<SchemataInsightFeature>());
        Assert.False(builder.HasFeature<SchemataInsightHttpFeature<SchemataInsightSource>>());
    }

    [Fact]
    public void MapHttp_For_The_Default_Entry_Closes_The_Transport_On_The_Built_In_Source() {
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseInsight().MapHttp();

        Assert.True(builder.HasFeature<SchemataInsightHttpFeature<SchemataInsightSource>>());
    }

    [Fact]
    public void Attach_Authorize_Filter_When_Parameterless_WithAuthentication_Is_Configured() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions();
        new SchemataInsightBuilder(new(), services).WithAuthentication();
        new SchemataInsightHttpFeature<SchemataInsightSource>().ConfigureServices(
            services, new(), new(), new ConfigurationBuilder().Build(), null!);

        using var provider = services.BuildServiceProvider();
        var mvc = provider.GetRequiredService<IOptions<MvcOptions>>().Value;
        var application = new ApplicationModel();
        var model = new ControllerModel(typeof(InsightController).GetTypeInfo(), []);
        application.Controllers.Add(model);
        foreach (var convention in mvc.Conventions) {
            convention.Apply(application);
        }

        var filter = Assert.Single(model.Filters.OfType<AuthorizeFilter>());
        Assert.NotNull(filter.Policy);
        Assert.Empty(filter.Policy.AuthenticationSchemes);
    }

    private sealed class TransportSource : SchemataInsightSource;
}
