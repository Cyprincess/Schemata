using Microsoft.Extensions.DependencyInjection;
using Schemata.Expressions.Skeleton;
using Xunit;

namespace Schemata.Expressions.Aip.Integration.Tests;

public sealed class LanguageActivationShould
{
    [Theory]
    [InlineData(false, FilteringMode.Strict)]
    [InlineData(true, FilteringMode.Residual)]
    public void Enablement_Selects_The_Module_Language_And_Applies_Its_Overrides(bool configured, FilteringMode expected) {
        var module = new Module();
        if (configured) {
            module.UseAip(entry => entry.Filtering = FilteringMode.Residual);
        } else {
            module.UseAip();
        }
        using var host = module.Services.BuildServiceProvider();
        var language = ExpressionLanguageResolver.Resolve(module.Languages, null, host.GetKeyedService<ExpressionLanguageDescriptor>);
        var compiler = host.GetRequiredKeyedService<IExpressionCompiler>(language.Language);
        var matches = compiler.Compile<Row, bool>(compiler.Parse("score >= 18")).Compile();

        Assert.Equal(ExpressionLanguages.Aip, language.Language);
        Assert.Equal(expected, language.Filtering);
        Assert.True(matches(new(18)));
        Assert.False(matches(new(17)));
    }

    [Fact]
    public void Module_Enablement_Keeps_Configured_Host_Defaults() {
        var module = new Module();
        module.Services.AddAipExpressions(options => {
            options.Filtering = FilteringMode.Residual;
            options.MaxResidualScanRows = 5_000;
        });
        module.UseAip();
        using var host = module.Services.BuildServiceProvider();

        var language = ExpressionLanguageResolver.Resolve(module.Languages, null, host.GetKeyedService<ExpressionLanguageDescriptor>);

        Assert.Equal(new ResolvedLanguage(ExpressionLanguages.Aip, FilteringMode.Residual, 5_000), language);
    }

    [Theory]
    [InlineData(false, false, false, FilteringMode.Strict, 10_000)]
    [InlineData(true, false, false, FilteringMode.Residual, 5_000)]
    [InlineData(true, true, false, FilteringMode.Residual, 5_000)]
    [InlineData(true, false, true, FilteringMode.Strict, 5_000)]
    public void Host_Registration_Provides_Defaults_And_Changes_Them_Only_When_Configured(bool configured, bool repeat,
        bool replaceMode, FilteringMode filtering, int scanLimit) {
        var services = new ServiceCollection();
        if (configured) {
            services.AddAipExpressions(options => {
                options.Filtering = FilteringMode.Residual;
                options.MaxResidualScanRows = 5_000;
            });
        } else {
            services.AddAipExpressions();
        }
        if (repeat) {
            services.AddAipExpressions();
        }
        if (replaceMode) {
            services.AddAipExpressions(options => options.Filtering = FilteringMode.Strict);
        }
        var module = new ExpressionLanguageProfile();
        module.Enable(ExpressionLanguages.Aip);
        using var host = services.BuildServiceProvider();

        var language = ExpressionLanguageResolver.Resolve(module, ExpressionLanguages.Aip, host.GetKeyedService<ExpressionLanguageDescriptor>);
        var descriptor = host.GetRequiredKeyedService<ExpressionLanguageDescriptor>(language.Language);

        Assert.Equal(new ResolvedLanguage(ExpressionLanguages.Aip, filtering, scanLimit), language);
        Assert.Equal(language.Language, descriptor.Language);
        Assert.Equal(configured ? filtering : FilteringMode.Default, descriptor.Filtering);
        Assert.False(descriptor.SupportsValues);
    }

    [Fact]
    public void Repeated_Registration_Provides_One_Working_Language_Implementation_Per_Role() {
        var services = new ServiceCollection();
        services.AddAipExpressions();
        services.AddAipExpressions();
        using var host = services.BuildServiceProvider();
        const string language = ExpressionLanguages.Aip;
        var compiler = Assert.Single(host.GetKeyedServices<IExpressionCompiler>(language));
        var planner = Assert.Single(host.GetKeyedServices<IExpressionPushdownPlanner>(language));
        var references = Assert.Single(host.GetKeyedServices<IExpressionReferenceProvider>(language));
        var tree = compiler.Parse("score = 18");
        var plan = planner.Plan(tree, ExpressionCapabilities.Relational, typeof(Row));

        Assert.Null(plan.Residual);
        Assert.NotNull(plan.Pushed);
        var match = compiler.Compile<Row, bool>(plan.Pushed).Compile();
        Assert.True(match(new(18)));
        Assert.False(match(new(17)));
        Assert.Equal("score", Assert.Single(Assert.Single(references.Analyze(tree).References).Path));
    }

    private sealed class Module : IExpressionLanguageBuilder
    {
        public IServiceCollection Services { get; } = new ServiceCollection();

        public ExpressionLanguageProfile Languages { get; } = new();
    }

    private sealed record Row(long Score);
}
