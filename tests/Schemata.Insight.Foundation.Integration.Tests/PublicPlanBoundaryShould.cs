using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Core;
using Schemata.Insight.Foundation;
using Schemata.Insight.Foundation.Drivers;
using Schemata.Insight.Foundation.Execution;
using Schemata.Insight.Foundation.Planning;
using Schemata.Insight.Skeleton;
using Schemata.Insight.Skeleton.Plan;
using Xunit;

using Schemata.Abstractions.Advisors;
namespace Schemata.Insight.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class PublicPlanBoundaryShould
{
    [Theory]
    [InlineData("binding", "UNKNOWN_SOURCE_NAME")]
    [InlineData("resource", "INVALID_ARGUMENT")]
    public async Task DirectPlan_RejectsUnregisteredOrObsoleteRepositoryBinding(string parameter, string reason) {
        using var services = new ServiceCollection().BuildServiceProvider();
        var source = new SourceNode("n", new("repository", new Dictionary<string, object?> { [parameter] = "unregistered" })) {
            SourceSet = ImmutableHashSet.Create("n"),
        };
        var executor = new PlanExecutor(services, new(services), Options.Create(new SchemataInsightOptions()));
        var error = await Assert.ThrowsAsync<InsightValidationException>(async () => await executor.MaterializeAsync(source, new(), null, new AdviceContext(services)));
        Assert.Equal(reason, error.Reason);
        if (parameter == "binding") Assert.Equal("unregistered", error.Metadata!["name"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectPlan_RejectsHiddenField_EvenWithoutRowSecurity(bool enforceSecurity) {
        var services = new ServiceCollection();
        new SchemataInsightBuilder(new SchemataOptions(), services)
            .AddRepositorySource<Node, Node>("nodes", n => n)
            .AddSourceDriver<RepositoryDriver>(RepositoryDriver.DriverName);
        using var provider = services.BuildServiceProvider();
        var source = new SourceNode("n", new("repository", new Dictionary<string, object?> { ["binding"] = "nodes" })) {
            SourceSet = ImmutableHashSet.Create("n"),
        };
        var plan = new SelectionNode(source, [new("hidden", SelectionKind.Field, "n.hidden", null, [], null)]) {
            SourceSet = source.SourceSet,
        };
        var executor = new PlanExecutor(provider, new(provider), Options.Create(new SchemataInsightOptions()));
        var error = await Assert.ThrowsAsync<InsightValidationException>(async () =>
            await executor.MaterializeAsync(plan, new(), null, new AdviceContext(provider), enforceSecurity));
        Assert.Equal("INVALID_ARGUMENT", error.Reason);
        Assert.Equal("hidden", error.Metadata!["field"]);
    }


    private sealed class Node
    {
        public string? Value { get; set; }
        [JsonIgnore] public string? Hidden { get; set; }
    }
}
