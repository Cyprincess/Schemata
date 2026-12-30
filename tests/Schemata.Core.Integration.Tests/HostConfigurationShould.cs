using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Core.Features;
using Xunit;

namespace Schemata.Core.Integration.Tests;

public sealed class HostConfigurationShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Invoke_AppliesStagedAndDeferredOptionsOnce(bool withFeature) {
        var services = new ServiceCollection();
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), Mock.Of<IWebHostEnvironment>());
        if (withFeature) {
            builder.AddFeature<SchemataRoutingFeature>();
        }

        builder.ConfigureServices(staged => staged.Configure<TestOptions>(options => options.Value += 21));
        builder.Configure<TestOptions>(options => options.Value *= 2);

        builder.Invoke(services);
        builder.Invoke(services);

        using var provider = services.BuildServiceProvider();

        Assert.Equal(42, provider.GetRequiredService<IOptions<TestOptions>>().Value.Value);
    }

    [Fact]
    public void Invoke_Rejects_An_Unconsumed_Two_Parameter_Configurator() {
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), Mock.Of<IWebHostEnvironment>());
        builder.Configure<string, TestOptions>((_, _) => { });

        var error = Assert.Throws<InvalidOperationException>(() => builder.Invoke(new ServiceCollection()));

        Assert.Contains(typeof(TestOptions).FullName!, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Invoke_Applies_A_Two_Parameter_Configurator_Through_Its_Owning_Feature() {
        var services = new ServiceCollection();
        var builder  = new SchemataBuilder(new ConfigurationBuilder().Build(), Mock.Of<IWebHostEnvironment>());
        builder.AddFeature<ConsumingFeature>();
        builder.Configure<string, TestOptions>((value, options) => options.Value += value.Length);

        builder.Invoke(services);

        using var provider = services.BuildServiceProvider();
        Assert.Equal(5, provider.GetRequiredService<IOptions<TestOptions>>().Value.Value);
    }

    [Fact]
    public void Repeated_Host_Registration_Rejects_Before_Invoking_The_Second_Callback() {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        var environment = Mock.Of<IWebHostEnvironment>();
        services.AddSchemata(configuration, environment, schema =>
            schema.ConfigureServices(staged => staged.AddSingleton(new TestOptions { Value = 42 })));

        var secondCallbackInvoked = false;
        Assert.Throws<InvalidOperationException>(() => services.AddSchemata(configuration, environment, schema => {
            secondCallbackInvoked = true;
            schema.ConfigureServices(staged => staged.AddSingleton(new TestOptions { Value = -1 }));
        }));

        Assert.False(secondCallbackInvoked);
        using var provider = services.BuildServiceProvider();
        Assert.Equal(42, provider.GetRequiredService<TestOptions>().Value);
    }

    [Fact]
    public void Use_The_Service_Phases_Feature_Instances_For_Application_And_Endpoints() {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        var environment = Mock.Of<IWebHostEnvironment>();
        var selected = new PhaseFeature();
        var late = new LatePhaseFeature();
        services.AddSchemata(configuration, environment, schema => schema.Options.AddFeature(typeof(PhaseFeature), selected));

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<SchemataOptions>().AddFeature(typeof(LatePhaseFeature), late);
        var app = new ApplicationBuilder(provider);
        app.UseSchemata(configuration, environment);
        Mock.Of<IEndpointRouteBuilder>().UseSchemata(app, configuration, environment);

        Assert.Equal(["services", "application", "endpoints"], selected.Phases);
        Assert.Empty(late.Phases);
    }

    [Fact]
    public void Json_Long_Uses_An_Invariant_Negative_Sign() {
        var previous = CultureInfo.CurrentCulture;
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NegativeSign = "~";
        var services = new ServiceCollection();
        services.AddSchemataJsonSerializer(_ => { });
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;

        try {
            CultureInfo.CurrentCulture = culture;
            Assert.Equal("\"-9007199254740993\"", JsonSerializer.Serialize(-9007199254740993L, options));
            Assert.Equal(-9007199254740993L, JsonSerializer.Deserialize<long>("\"-9007199254740993\"", options));
        } finally {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void AddSchemataJsonSerializer_Shapes_Mvc_Json_Options_Without_A_Controllers_Feature() {
        var services = new ServiceCollection();

        services.AddSchemataJsonSerializer(_ => { });
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        var json = JsonSerializer.Serialize(new MvcPayload(new() { ["BookCount"] = 7 }), options);
        using var shaped = JsonDocument.Parse(json);
        Assert.Equal(7, shaped.RootElement.GetProperty("copy_totals").GetProperty("book_count").GetInt32());
        Assert.Equal(8, JsonSerializer.Deserialize<MvcPayload>("{\"copy_totals\":{\"book_count\":\"8\"}}", options)?.CopyTotals["book_count"]);
    }

    [Fact]
    public async Task Honor_Consumer_Proxy_Trust_Through_The_Middleware_Pipeline() {
        var context = await InvokeForwardedHeaders(
            IPAddress.Loopback,
            options => {
                options.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
                options.KnownProxies.Clear();
                options.KnownProxies.Add(IPAddress.Parse("203.0.113.1"));
                options.KnownIPNetworks.Clear();
            },
            request => request.Headers[ForwardedHeadersDefaults.XForwardedForHeaderName] = "198.51.100.7");

        Assert.Equal(IPAddress.Loopback, context.Connection.RemoteIpAddress);
    }

    [Fact]
    public async Task Honor_Consumer_Header_Selection_Through_The_Middleware_Pipeline() {
        var context = await InvokeForwardedHeaders(
            IPAddress.Loopback,
            options => options.ForwardedHeaders = ForwardedHeaders.XForwardedFor,
            request => {
                request.Headers[ForwardedHeadersDefaults.XForwardedForHeaderName]   = "198.51.100.7";
                request.Headers[ForwardedHeadersDefaults.XForwardedProtoHeaderName] = "https";
            });

        Assert.Equal(IPAddress.Parse("198.51.100.7"), context.Connection.RemoteIpAddress);
        Assert.Equal("http", context.Request.Scheme);
    }

    [Theory]
    [InlineData("127.0.0.1", "198.51.100.7", "https")]
    [InlineData("203.0.113.1", "203.0.113.1", "http")]
    public async Task Trust_Only_Loopback_Proxies_By_Default(string peer, string expectedAddress, string expectedScheme) {
        var context = await InvokeForwardedHeaders(
            IPAddress.Parse(peer),
            null,
            request => {
                request.Headers[ForwardedHeadersDefaults.XForwardedForHeaderName]   = "198.51.100.7";
                request.Headers[ForwardedHeadersDefaults.XForwardedProtoHeaderName] = "https";
            });

        Assert.Equal(IPAddress.Parse(expectedAddress), context.Connection.RemoteIpAddress);
        Assert.Equal(expectedScheme, context.Request.Scheme);
    }

    private static async Task<DefaultHttpContext> InvokeForwardedHeaders(
        IPAddress                        peer,
        Action<ForwardedHeadersOptions>? configure,
        Action<HttpRequest>                prepare
    ) {
        var configuration = new ConfigurationBuilder().Build();
        var environment   = Mock.Of<IWebHostEnvironment>();
        var services      = new ServiceCollection();

        services.AddSchemata(configuration, environment, schema => schema.UseForwardedHeaders(configure));
        services.AddLogging();

        using var provider = services.BuildServiceProvider();
        var app = new ApplicationBuilder(provider);
        app.UseSchemata(configuration, environment);
        var pipeline = app.Build();

        var context = new DefaultHttpContext { Connection = { RemoteIpAddress = peer } };
        context.Request.Scheme = "http";
        prepare(context.Request);
        await pipeline(context);
        return context;
    }

    private class PhaseFeature : FeatureBase
    {
        public List<string> Phases { get; } = [];

        public override void ConfigureServices(IServiceCollection services, SchemataOptions schemata, Configurators configurators,
            IConfiguration configuration, IWebHostEnvironment environment) => Phases.Add("services");

        public override void ConfigureApplication(IApplicationBuilder app, IConfiguration configuration,
            IWebHostEnvironment environment) => Phases.Add("application");

        public override void ConfigureEndpoints(IApplicationBuilder app, IEndpointRouteBuilder endpoints,
            IConfiguration configuration, IWebHostEnvironment environment) => Phases.Add("endpoints");
    }

    private sealed class LatePhaseFeature : PhaseFeature;

    public sealed class TestOptions
    {
        public int Value { get; set; }
    }

    public sealed record MvcPayload(Dictionary<string, int> CopyTotals);

    public sealed class ConsumingFeature : FeatureBase
    {
        public override void ConfigureServices(IServiceCollection services, SchemataOptions schemata, Configurators configurators,
            IConfiguration configuration, IWebHostEnvironment environment) {
            var configure = configurators.PopOrDefault<string, TestOptions>();
            services.Configure<TestOptions>(options => configure("hello", options));
        }
    }
}
