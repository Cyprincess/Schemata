using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Schemata.Core.Features;
using Xunit;

namespace Schemata.Core.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class FeatureFinalizationShould
{
    [Theory]
    [InlineData(10, "early", "late")]
    [InlineData(5, "late", "early")]
    public async Task Finalize_Features_Added_During_Service_Configuration_Once_In_Order(
        int lateOrder, string first, string second
    ) {
        var trace = new PhaseTrace();
        using var host = await new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureServices((context, services) => services.AddSchemata(context.Configuration, context.HostingEnvironment, schema => {
                schema.UseRouting();
                schema.Options.AddFeature(typeof(EarlyFeature), new EarlyFeature(trace, lateOrder));
            }))
            .Configure(_ => { })).StartAsync();
        using var client = host.GetTestClient();
        using var response = await client.GetAsync("/finalized");

        Assert.Equal(new[] { "early" }, trace.ServiceHooks);
        Assert.Equal(new[] { first, second }, trace.Finalizers);
        Assert.Equal(new[] { "late", "early" }, trace.EndpointHooks);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new[] { "late:ready", "early" }, response.Headers.GetValues("X-Feature"));
        Assert.Equal("ready:ready", await response.Content.ReadAsStringAsync());
    }

    private sealed class PhaseTrace
    {
        public List<string> ServiceHooks { get; } = [];
        public List<string> Finalizers { get; } = [];
        public List<string> EndpointHooks { get; } = [];
    }

    private sealed class EarlyFeature(PhaseTrace trace, int lateOrder) : FeatureBase, IFeatureFinalizer
    {
        public override int Order => 10;

        public override void ConfigureServices(IServiceCollection services, SchemataOptions schemata, Configurators configurators,
            IConfiguration configuration, IWebHostEnvironment environment) {
            trace.ServiceHooks.Add("early");
            schemata.AddFeature(typeof(LateFeature), new LateFeature(trace, lateOrder));
        }

        public void FinalizeServices(IServiceCollection services, SchemataOptions schemata, Configurators configurators,
            IConfiguration configuration, IWebHostEnvironment environment) {
            trace.Finalizers.Add("early");
        }

        public override void ConfigureApplication(IApplicationBuilder app, IConfiguration configuration, IWebHostEnvironment environment) {
            app.Use(next => context => {
                context.Response.Headers.Append("X-Feature", "early");
                return next(context);
            });
        }

        public override void ConfigureEndpoints(IApplicationBuilder app, IEndpointRouteBuilder endpoints,
            IConfiguration configuration, IWebHostEnvironment environment) {
            trace.EndpointHooks.Add("early");
        }
    }

    private sealed class LateFeature(PhaseTrace trace, int order) : FeatureBase, IFeatureFinalizer
    {
        private FinalizedValue? _value;

        public override int Order => order;
        public override int Priority => 0;

        public override void ConfigureServices(IServiceCollection services, SchemataOptions schemata, Configurators configurators,
            IConfiguration configuration, IWebHostEnvironment environment) {
            trace.ServiceHooks.Add("late");
        }

        public void FinalizeServices(IServiceCollection services, SchemataOptions schemata, Configurators configurators,
            IConfiguration configuration, IWebHostEnvironment environment) {
            trace.Finalizers.Add("late");
            _value = new("ready");
            services.AddSingleton(_value);
        }

        public override void ConfigureApplication(IApplicationBuilder app, IConfiguration configuration, IWebHostEnvironment environment) {
            var value = app.ApplicationServices.GetRequiredService<FinalizedValue>();
            app.Use(next => context => {
                context.Response.Headers.Append("X-Feature", $"late:{value.Text}");
                return next(context);
            });
        }

        public override void ConfigureEndpoints(IApplicationBuilder app, IEndpointRouteBuilder endpoints,
            IConfiguration configuration, IWebHostEnvironment environment) {
            trace.EndpointHooks.Add("late");
            endpoints.MapGet("/finalized", (HttpContext context) => {
                var value = context.RequestServices.GetRequiredService<FinalizedValue>();
                return $"{_value?.Text}:{value.Text}";
            });
        }
    }

    private sealed record FinalizedValue(string Text);
}
