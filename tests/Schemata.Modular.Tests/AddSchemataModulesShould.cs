using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Core;
using Xunit;

namespace Schemata.Modular.Tests;

public sealed class AddSchemataModulesShould
{
    private static readonly IConfiguration Configuration = new ConfigurationBuilder().Build();

    private static IWebHostEnvironment Environment { get; } = new Mock<IWebHostEnvironment>().Object;

    [Fact]
    public void Run_The_Runners_ConfigureServices_Exactly_Once_For_Repeated_Calls() {
        var services = new ServiceCollection();
        var schemata  = new SchemataOptions();
        TestRunner.Reset();

        services.AddSchemataModules<TestProvider, TestRunner>(schemata, Configuration, Environment);
        services.AddSchemataModules<TestProvider, TestRunner>(schemata, Configuration, Environment);

        Assert.Equal(1, TestRunner.Calls);
    }

    [Fact]
    public void Fail_Explicitly_When_A_Second_Call_Selects_A_Different_Runner() {
        var services = new ServiceCollection();
        var schemata  = new SchemataOptions();

        services.AddSchemataModules<TestProvider, TestRunner>(schemata, Configuration, Environment);

        var ex = Assert.Throws<InvalidOperationException>(
            () => services.AddSchemataModules<TestProvider, OtherRunner>(schemata, Configuration, Environment));
        Assert.Contains(nameof(TestRunner), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Not_Run_Discovery_Again_For_Repeated_Same_Selection() {
        TestRunner.Reset();
        var services = new ServiceCollection();
        var schemata  = new SchemataOptions();
        TestProvider.Discoveries = 0;

        services.AddSchemataModules<TestProvider, TestRunner>(schemata, Configuration, Environment);
        services.AddSchemataModules<TestProvider, TestRunner>(schemata, Configuration, Environment);

        Assert.Equal(1, TestProvider.Discoveries);
        Assert.Equal(1, TestRunner.Calls);
    }

    [Fact]
    public void Fail_Explicitly_When_A_Second_Call_Selects_A_Different_Provider() {
        var services = new ServiceCollection();
        var schemata  = new SchemataOptions();

        services.AddSchemataModules<TestProvider, TestRunner>(schemata, Configuration, Environment);

        var ex = Assert.Throws<InvalidOperationException>(
            () => services.AddSchemataModules<OtherProvider, TestRunner>(schemata, Configuration, Environment));
        Assert.Contains(nameof(TestProvider), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Not_Pollute_The_Committed_Snapshot_When_Rejecting_A_Conflicting_Selection() {
        var services = new ServiceCollection();
        var schemata  = new SchemataOptions();

        services.AddSchemataModules<TestProvider, TestRunner>(schemata, Configuration, Environment);

        Assert.Throws<InvalidOperationException>(
            () => services.AddSchemataModules<OtherProvider, OtherRunner>(schemata, Configuration, Environment));

        var modules = schemata.GetModules();
        Assert.NotNull(modules);
        Assert.Equal("Discovered", Assert.Single(modules).Name);
    }

    [Fact]
    public void Fail_Explicitly_When_A_Second_Instance_Of_The_Same_Runner_Type_Is_Selected() {
        var services = new ServiceCollection();
        var schemata = new SchemataOptions();
        var first    = new TestRunner();
        var second   = new TestRunner();

        services.AddSchemataModules<TestProvider, TestRunner>(schemata, Configuration, Environment, first);

        var ex = Assert.Throws<InvalidOperationException>(
            () => services.AddSchemataModules<TestProvider, TestRunner>(schemata, Configuration, Environment, second));
        Assert.Contains(nameof(TestRunner), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Return_Null_For_An_Idempotent_Repeat_Of_The_Same_Instance() {
        TestRunner.Reset();
        var services = new ServiceCollection();
        var schemata  = new SchemataOptions();
        var runner    = new TestRunner();

        services.AddSchemataModules<TestProvider, TestRunner>(schemata, Configuration, Environment, runner);
        var repeated = services.AddSchemataModules<TestProvider, TestRunner>(schemata, Configuration, Environment, runner);

        Assert.Null(repeated);
        Assert.Equal(1, TestRunner.Calls);
    }

    private sealed class TestProvider : IModulesProvider
    {
        public static int Discoveries { get; set; }

        public IEnumerable<ModuleDescriptor> GetModules() {
            Discoveries++;
            return [new("Discovered", typeof(TestProvider).Assembly, typeof(TestRunner), typeof(TestProvider))];
        }
    }

    private sealed class OtherProvider : IModulesProvider
    {
        public IEnumerable<ModuleDescriptor> GetModules() { return []; }
    }

    private sealed class TestRunner : IModulesRunner
    {
        private static int _calls;

        public static int Calls => _calls;

        public static void Reset() { _calls = 0; }

        public void ConfigureServices(IServiceCollection services, IConfiguration configuration, IWebHostEnvironment environment) {
            _calls++;
        }

        public void ConfigureApplication(Microsoft.AspNetCore.Builder.IApplicationBuilder app, IConfiguration configuration, IWebHostEnvironment environment) {
        }

        public void ConfigureEndpoints(Microsoft.AspNetCore.Builder.IApplicationBuilder app, Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints, IConfiguration configuration, IWebHostEnvironment environment) {
        }
    }

    private sealed class OtherRunner : IModulesRunner
    {
        public void ConfigureServices(IServiceCollection services, IConfiguration configuration, IWebHostEnvironment environment) { }

        public void ConfigureApplication(Microsoft.AspNetCore.Builder.IApplicationBuilder app, IConfiguration configuration, IWebHostEnvironment environment) { }

        public void ConfigureEndpoints(Microsoft.AspNetCore.Builder.IApplicationBuilder app, Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints, IConfiguration configuration, IWebHostEnvironment environment) { }
    }
}
