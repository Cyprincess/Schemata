using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Expressions.Skeleton;
using Xunit;

namespace Schemata.Expressions.Aip.Tests;

public class ExpressionLanguageBuilderExtensionsShould
{
    [Fact]
    public void Enables_Aip_And_Registers_Resolvable_Compiler() {
        var services = new ServiceCollection();
        var languages = new ExpressionLanguageProfile();
        var builder = new Mock<IExpressionLanguageBuilder>(MockBehavior.Strict);
        builder.SetupGet(value => value.Services).Returns(services);
        builder.SetupGet(value => value.Languages).Returns(languages);

        builder.Object.UseAip();

        var entry = Assert.Single(languages.Languages);
        Assert.Equal(ExpressionLanguages.Aip, entry.Language);

        var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetKeyedService<IExpressionCompiler>(ExpressionLanguages.Aip));
    }

    [Fact]
    public void Applies_Entry_Configuration() {
        var services = new ServiceCollection();
        var languages = new ExpressionLanguageProfile();
        var builder = new Mock<IExpressionLanguageBuilder>(MockBehavior.Strict);
        builder.SetupGet(value => value.Services).Returns(services);
        builder.SetupGet(value => value.Languages).Returns(languages);

        builder.Object.UseAip(e => e.Filtering = FilteringMode.Residual);

        Assert.Equal(FilteringMode.Residual, Assert.Single(languages.Languages).Filtering);
    }

    [Fact]
    public void Keeps_Global_Defaults_When_Enabled_Without_Configure() {
        var services = new ServiceCollection();
        services.AddAipExpressions(o => {
            o.Filtering           = FilteringMode.Residual;
            o.MaxResidualScanRows = 5_000;
        });
        var languages = new ExpressionLanguageProfile();
        var builder = new Mock<IExpressionLanguageBuilder>(MockBehavior.Strict);
        builder.SetupGet(value => value.Services).Returns(services);
        builder.SetupGet(value => value.Languages).Returns(languages);

        builder.Object.UseAip();

        var descriptor = services.BuildServiceProvider().GetKeyedService<ExpressionLanguageDescriptor>(ExpressionLanguages.Aip);
        Assert.NotNull(descriptor);
        Assert.Equal(FilteringMode.Residual, descriptor.Filtering);
        Assert.Equal(5_000, descriptor.MaxResidualScanRows);
    }
}
