using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;
using Schemata.Core.Linking;
using Schemata.Flow.Foundation.Linking;
using Schemata.Flow.Grpc.Linking;
using Schemata.Flow.Grpc.Wire;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Tests.FlowTransport;
using Xunit;

namespace Schemata.Flow.Grpc.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class PackageLinkShould
{
    [Fact]
    public void Suppress_Definitions_Target_And_Reverse_Resolution_When_Not_Mapped() {
        var registry = new ResourceRegistry();
        registry.Add(new ResourceAttribute(typeof(PackagedProcess)) { Operations = [Operations.List] }, []);
        var process = new PackagedProcess { CanonicalName = "processes/process", DefinitionName = "orders", DefinitionVersion = "two" };
        var context = new LinkContext(new ResourceInstanceTarget(typeof(PackagedProcess), process.CanonicalName), process, registry.GetResource(typeof(PackagedProcess)));
        var semantics = new FlowLinkContributor<PackagedProcess, PackagedToken, SchemataProcessTransition>();
        var definitions = Assert.IsType<DomainOperationTarget>(Assert.Single(semantics.GetLinks(context)).Target);
        Assert.Equal(FlowConstants.LinkOperations.Definitions, definitions.Operation);
        Assert.Equal("orders", definitions.Parameters!["definitionName"]);
        Assert.Equal("two", definitions.Parameters["definitionVersion"]);
        var resolver = new FlowGrpcLinkTargetResolver([]);
        Assert.Null(resolver.Resolve(definitions));
        Assert.Null(resolver.GetTarget("/schemata.flow.v1.ProcessDefinitionService/ListProcessDefinitions", new ListProcessDefinitionsRequest(), null));
    }
}
