using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Expressions.Skeleton;
using Xunit;

namespace Schemata.Expressions.Aip.Tests;

public class ServiceCollectionExtensionsShould
{
    [Fact]
    public void Registers_Configured_Descriptor_Under_Language_Key() {
        var services = new ServiceCollection();
        services.AddAipExpressions(o => o.Filtering = FilteringMode.Residual);
        var provider = services.BuildServiceProvider();

        var descriptor = provider.GetKeyedService<ExpressionLanguageDescriptor>(ExpressionLanguages.Aip);

        Assert.NotNull(descriptor);
        Assert.Equal(ExpressionLanguages.Aip, descriptor.Language);
        Assert.Equal(FilteringMode.Residual, descriptor.Filtering);
        Assert.False(descriptor.SupportsValues);
    }

    [Fact]
    public void Registers_Default_Descriptor_When_Not_Configured() {
        var services = new ServiceCollection();
        services.AddAipExpressions();
        var provider = services.BuildServiceProvider();

        var descriptor = provider.GetKeyedService<ExpressionLanguageDescriptor>(ExpressionLanguages.Aip);

        Assert.NotNull(descriptor);
        Assert.Equal(FilteringMode.Default, descriptor.Filtering);
    }

    [Fact]
    public void Keeps_Configured_Defaults_When_Called_Again_Without_Configure() {
        var services = new ServiceCollection();
        services.AddAipExpressions(o => {
            o.Filtering           = FilteringMode.Residual;
            o.MaxResidualScanRows = 5_000;
        });
        services.AddAipExpressions();

        var descriptor = services.BuildServiceProvider().GetKeyedService<ExpressionLanguageDescriptor>(ExpressionLanguages.Aip);

        Assert.NotNull(descriptor);
        Assert.Equal(FilteringMode.Residual, descriptor.Filtering);
        Assert.Equal(5_000, descriptor.MaxResidualScanRows);
    }

    [Fact]
    public void Replaces_Defaults_When_Reconfigured() {
        var services = new ServiceCollection();
        services.AddAipExpressions(o => o.Filtering = FilteringMode.Residual);
        services.AddAipExpressions(o => o.Filtering = FilteringMode.Strict);

        var descriptor = services.BuildServiceProvider().GetKeyedService<ExpressionLanguageDescriptor>(ExpressionLanguages.Aip);

        Assert.NotNull(descriptor);
        Assert.Equal(FilteringMode.Strict, descriptor.Filtering);
    }

    [Fact]
    public void Registers_Services_Once_Across_Repeated_Calls() {
        var services = new ServiceCollection();

        services.AddAipExpressions();
        services.AddAipExpressions();

        Assert.Single(services, d => d.ServiceType == typeof(IExpressionCompiler) && Equals(d.ServiceKey, ExpressionLanguages.Aip));
        Assert.Single(services, d => d.ServiceType == typeof(IExpressionPushdownPlanner) && Equals(d.ServiceKey, ExpressionLanguages.Aip));
        Assert.Single(services, d => d.ServiceType == typeof(IExpressionReferenceProvider) && Equals(d.ServiceKey, ExpressionLanguages.Aip));
        Assert.Single(services, d => d.ServiceType == typeof(ExpressionLanguageDescriptor) && Equals(d.ServiceKey, ExpressionLanguages.Aip));
    }
}
