using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Insight.Foundation;
using Schemata.Report.Skeleton.Entities;
using Schemata.Scheduling.Foundation.Builders;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;
using SchemataFlowBuilder = Schemata.Flow.Foundation.Builders.SchemataFlowBuilder<
    Schemata.Flow.Skeleton.Entities.SchemataProcess,
    Schemata.Flow.Skeleton.Entities.SchemataProcessToken,
    Schemata.Flow.Skeleton.Entities.SchemataProcessTransition,
    Schemata.Flow.Skeleton.Entities.SchemataProcessCompensation,
    Schemata.Flow.Skeleton.Entities.SchemataProcessParticipant,
    Schemata.Flow.Skeleton.Entities.SchemataProcessSource,
    Schemata.Flow.Skeleton.Entities.SchemataFlowEffectIntent>;

namespace Schemata.Security.Tests;

[Trait("Layer", "Component")]
public sealed class ResourceBuilderSecurityExtensionsShould
{
    [Fact]
    public void Preserve_The_Concrete_Builder_Through_Security_Activation() {
        Assert.IsType<SchemataResourceBuilder>(ActivateResource());
        Assert.IsType<SchemataFlowBuilder>(ActivateFlow());
        Assert.IsType<Report.Foundation.SchemataReportBuilder<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>(ActivateReport());
        Assert.IsType<SchedulingBuilder<SchemataJob, SchemataJobExecution>>(ActivateScheduling());
    }

    [Fact]
    public void Reject_A_Builder_Without_Security_Registration() {
        var exception = Assert.Throws<InvalidOperationException>(() => new UnregisteredBuilder().WithAuthentication());

        Assert.Contains("ResourceSecurityRegistration", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Register_Insight_Authentication_Policy_For_Named_And_Default_Schemes_And_Omit_When_Unconfigured() {
        var unconfigured = new ServiceCollection();
        new SchemataInsightBuilder(new(), unconfigured);
        using var unconfiguredProvider = unconfigured.BuildServiceProvider();
        Assert.Null(unconfiguredProvider.GetService<InsightAuthenticationPolicy>());

        var named = new ServiceCollection();
        new SchemataInsightBuilder(new(), named).WithAuthentication("test");
        using var namedProvider = named.BuildServiceProvider();
        var namedPolicy = namedProvider.GetService<InsightAuthenticationPolicy>();
        Assert.NotNull(namedPolicy);
        Assert.Equal("test", namedPolicy.Scheme);

        var defaultScheme = new ServiceCollection();
        new SchemataInsightBuilder(new(), defaultScheme).WithAuthentication();
        using var defaultProvider = defaultScheme.BuildServiceProvider();
        var defaultPolicy = defaultProvider.GetService<InsightAuthenticationPolicy>();
        Assert.NotNull(defaultPolicy);
        Assert.Null(defaultPolicy.Scheme);
    }

    private static SchemataResourceBuilder ActivateResource() {
        return new SchemataResourceBuilder(new(), new ServiceCollection()).WithAuthentication("test").WithAuthorization();
    }

    private static SchemataFlowBuilder ActivateFlow() {
        return new SchemataFlowBuilder(new(), new ServiceCollection()).WithAuthentication("test").WithAuthorization();
    }

    private static Report.Foundation.SchemataReportBuilder<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk> ActivateReport() {
        return new Report.Foundation.SchemataReportBuilder<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>(new(), new ServiceCollection()).WithAuthentication("test").WithAuthorization();
    }

    private static SchedulingBuilder<SchemataJob, SchemataJobExecution> ActivateScheduling() {
        return new SchedulingBuilder<SchemataJob, SchemataJobExecution>(new(), new ServiceCollection()).WithAuthentication("test").WithAuthorization();
    }


    private sealed class UnregisteredBuilder : IResourceBuilder
    {
        public SchemataOptions Schemata { get; } = new();

        public IServiceCollection Services { get; } = new ServiceCollection();
    }
}
