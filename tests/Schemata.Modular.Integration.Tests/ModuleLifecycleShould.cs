using System.Collections.Generic;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Modular;
using Schemata.Core;
using Schemata.Modular.Features;
using Xunit;

namespace Schemata.Modular.Integration.Tests;

public sealed class ModuleLifecycleShould
{
    private static readonly IConfiguration Configuration = new ConfigurationBuilder().Build();

    private static IWebHostEnvironment Environment { get; } = new Mock<IWebHostEnvironment>().Object;

    [Fact]
    public void Use_The_Supplied_Instance_For_Every_Selection_Decision() {
        var services = new ServiceCollection();
        var schemata  = new SchemataOptions();
        var runner    = new TestRunner();

        var committed = services.AddSchemataModules<TestProvider, TestRunner>(schemata, Configuration, Environment, runner);

        Assert.Same(runner, committed);
        Assert.Equal(1, runner.ServiceCalls);

        using var provider = services.BuildServiceProvider();
        var app = new ApplicationBuilder(provider);
        var feature = new SchemataModulesFeature<TestProvider, TestRunner>();
        feature.ConfigureApplication(app, Configuration, Environment);

        Assert.Equal(1, runner.ApplicationCalls);
    }

    [Fact]
    public void Run_The_Runtime_Phases_On_The_DI_Registered_Runner() {
        var services = new ServiceCollection();
        var schemata  = new SchemataOptions();
        var feature   = new SchemataModulesFeature<TestProvider, TestRunner>();

        feature.ConfigureServices(services, schemata, new Configurators(), Configuration, Environment);

        using var provider = services.BuildServiceProvider();
        var app = new Mock<Microsoft.AspNetCore.Builder.IApplicationBuilder>();
        app.SetupGet(value => value.ApplicationServices).Returns(provider);
        var endpoints = new Mock<Microsoft.AspNetCore.Routing.IEndpointRouteBuilder>();

        feature.ConfigureApplication(app.Object, Configuration, Environment);
        feature.ConfigureEndpoints(app.Object, endpoints.Object, Configuration, Environment);

        var committed = Assert.IsType<TestRunner>(provider.GetRequiredService<IModulesRunner>());
        Assert.Equal(1, committed.ApplicationCalls);
        Assert.Equal(1, committed.EndpointsCalls);
        Assert.Equal(1, committed.ServiceCalls);
    }

    [Fact]
    public void Keep_Runtime_Phases_Working_After_A_Repeated_ConfigureServices() {
        var services = new ServiceCollection();
        var schemata  = new SchemataOptions();

        new SchemataModulesFeature<TestProvider, TestRunner>()
           .ConfigureServices(services, schemata, new Configurators(), Configuration, Environment);
        using var initialProvider = services.BuildServiceProvider();
        var initial = Assert.IsType<TestRunner>(initialProvider.GetRequiredService<IModulesRunner>());

        var feature = new SchemataModulesFeature<TestProvider, TestRunner>();
        feature.ConfigureServices(services, schemata, new Configurators(), Configuration, Environment);

        using var provider = services.BuildServiceProvider();
        feature.ConfigureApplication(new ApplicationBuilder(provider), Configuration, Environment);

        Assert.Same(initial, provider.GetRequiredService<IModulesRunner>());
        Assert.Equal(1, initial.ServiceCalls);
        Assert.Equal(1, initial.ApplicationCalls);
    }

    [Fact]
    public void Run_Each_Selected_Module_Instance_Once_Across_All_Phases() {
        RecordingModule.Constructions = 0;
        var services = new ServiceCollection();
        var selection = new SchemataOptions();
        var runner = services.AddSchemataModules<DuplicateModuleProvider, DefaultModulesRunner>(
            selection, Configuration, Environment);
        Assert.NotNull(runner);

        var unselected = new IndependentModule();
        services.AddSingleton<IModule>(unselected);
        using var provider = services.BuildServiceProvider();
        var app = new ApplicationBuilder(provider);
        runner.ConfigureApplication(app, Configuration, Environment);
        runner.ConfigureEndpoints(app, Mock.Of<IEndpointRouteBuilder>(), Configuration, Environment);

        Assert.Equal(1, RecordingModule.Constructions);
        Assert.Equal(["services", "application", "endpoints"], provider.GetRequiredService<RecordingModule>().Phases);
        Assert.Equal(["services", "application", "endpoints"], provider.GetRequiredService<IndependentModule>().Phases);
        Assert.Empty(unselected.Phases);
    }

    private sealed class DuplicateModuleProvider : IModulesProvider
    {
        public IEnumerable<ModuleDescriptor> GetModules() {
            yield return new("first", typeof(RecordingModule).Assembly, typeof(RecordingModule), typeof(TestProvider));
            yield return new("duplicate", typeof(RecordingModule).Assembly, typeof(RecordingModule), typeof(DuplicateModuleProvider));
            yield return new("independent", typeof(IndependentModule).Assembly, typeof(IndependentModule), typeof(DuplicateModuleProvider));
        }
    }

    private sealed class RecordingModule : LifecycleModule
    {
        public static int Constructions { get; set; }

        public RecordingModule() => Constructions++;
    }

    private sealed class IndependentModule : LifecycleModule;

    private abstract class LifecycleModule : ModuleBase
    {
        public List<string> Phases { get; } = [];

        public void ConfigureServices() => Phases.Add("services");

        public void ConfigureApplication() => Phases.Add("application");

        public void ConfigureEndpoints() => Phases.Add("endpoints");
    }

    private sealed class TestProvider : IModulesProvider
    {
        public IEnumerable<ModuleDescriptor> GetModules() => [];
    }

    private sealed class TestRunner : IModulesRunner
    {
        public int ServiceCalls { get; private set; }

        public int ApplicationCalls { get; private set; }

        public int EndpointsCalls { get; private set; }

        public void ConfigureServices(IServiceCollection services, IConfiguration configuration, IWebHostEnvironment environment) {
            ServiceCalls++;
        }

        public void ConfigureApplication(Microsoft.AspNetCore.Builder.IApplicationBuilder app, IConfiguration configuration, IWebHostEnvironment environment) {
            ApplicationCalls++;
        }

        public void ConfigureEndpoints(Microsoft.AspNetCore.Builder.IApplicationBuilder app, Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints, IConfiguration configuration, IWebHostEnvironment environment) {
            EndpointsCalls++;
        }
    }
}
