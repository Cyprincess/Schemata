using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Expressions.Skeleton;
using Schemata.Insight.Foundation;
using Schemata.Insight.Foundation.Catalog;
using Schemata.Insight.Foundation.Planning;
using Schemata.Insight.Skeleton;
using Schemata.Insight.Skeleton.Catalog;
using Schemata.Insight.Skeleton.Models;
using Schemata.Insight.Skeleton.Plan;
using Schemata.Insight.Skeleton.Queries;
using Xunit;

namespace Schemata.Insight.Foundation.Tests;

/// <summary>
///     The module's enabled-language profile, resolved through ExpressionLanguageResolver, governs
///     Insight admission and execution: globally registered but disabled languages are rejected, the
///     first enabled language is the default.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ExpressionLanguagePolicyShould
{
    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Rejects_A_Globally_Registered_Language_The_Profile_Disables() {
        await using var services = PlanningServices(Compiler("age > 1"), Compiler("age > 1"));
        var planner = new InsightPlanBuilder([Catalog()], services,
            Options.Create(new SchemataInsightOptions { Expressions = Profile("aip") }));

        var error = await Assert.ThrowsAsync<InsightValidationException>(async () => {
            await planner.BuildAsync(FilterRequest("cel"), CancellationToken.None);
        });

        Assert.Equal(InsightConstants.Reasons.UnknownExpressionLanguage, error.Reason);
        Assert.Equal("cel", error.Metadata!["language"]);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Defaults_Expressions_To_The_First_Enabled_Profile_Language() {
        var cel = Compiler("age > 1");
        var aip = new Mock<IExpressionCompiler>(MockBehavior.Strict);
        await using var services = PlanningServices(cel, aip);
        var planner = new InsightPlanBuilder([Catalog()], services,
            Options.Create(new SchemataInsightOptions { Expressions = Profile("cel", "aip") }));

        var plan = await planner.BuildAsync(FilterRequest(null), CancellationToken.None);

        var filter = Assert.IsType<FilterNode>(Assert.IsType<SelectionNode>(Assert.IsType<LimitNode>(plan).Input).Input);
        Assert.Equal("cel", filter.Predicate.Language);
        cel.Verify(compiler => compiler.Parse("age > 1"), Times.Once);
        aip.VerifyNoOtherCalls();
    }

    private static QueryInsightRequest FilterRequest(string? language) {
        return new() {
            Sources = [new() { Alias = "s", Name = "people" }],
            Language = language,
            Transformations = { new TransformationSpec { Filter = new() { Source = "age > 1" } } },
        };
    }

    private static IInsightSourceCatalog Catalog() {
        return new InMemoryInsightSourceCatalog(new Dictionary<string, SourceConfig> {
            ["people"] = new("probe", new Dictionary<string, object?>()),
        });
    }

    private static ExpressionLanguageProfile Profile(params string[] languages) {
        var profile = new ExpressionLanguageProfile();
        foreach (var language in languages) {
            profile.Enable(language);
        }

        return profile;
    }

    private static Mock<IExpressionCompiler> Compiler(string source) {
        var compiler = new Mock<IExpressionCompiler>(MockBehavior.Strict);
        compiler.Setup(value => value.Parse(source)).Returns(new Mock<IExpressionTree>().Object);
        return compiler;
    }

    private static ServiceProvider PlanningServices(Mock<IExpressionCompiler> cel, Mock<IExpressionCompiler> aip) {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IExpressionCompiler>("cel", cel.Object);
        services.AddKeyedSingleton<IExpressionCompiler>("aip", aip.Object);
        return services.BuildServiceProvider();
    }

}
