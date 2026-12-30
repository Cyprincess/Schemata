using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;
using Schemata.Core.Linking;
using Schemata.Transport.Grpc.Linking;
using Xunit;

namespace Schemata.Transport.Grpc.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ResourceLinkContributorShould
{
    [Fact]
    public void Resolve_Standard_Semantics_From_The_Final_Request_Provider() {
        var registry = new ResourceRegistry();
        registry.Add(new ResourceAttribute<Item>(), []);
        var accessor = new HttpContextAccessor();
        var contributor = new ResourceLinkContributor(accessor);
        var context = new LinkContext(new ResourceCollectionTarget(typeof(Item)),
            new ListResultBase<Item, Item> { NextPageToken = "second", TotalSize = 3 },
            registry.GetResource(typeof(Item)));
        Assert.Empty(contributor.GetLinks(context));

        var basis = new LinkPage(1, 1, "second");
        var policy = new Mock<IResourceLinkPolicy>();
        policy.Setup(value => value.ReadPage("second")).Returns(basis);
        policy.Setup(value => value.WritePage(basis, 2)).Returns("third");
        policy.Setup(value => value.EffectiveTotalSize(It.IsAny<ResourceRegistration?>())).Returns(TotalSizeMode.Exact);
        using var services = new ServiceCollection().AddSingleton(registry)
            .AddSingleton(policy.Object).AddTransient<ResourceLinkSemantics>().BuildServiceProvider();
        accessor.HttpContext = new DefaultHttpContext { RequestServices = services };
        try {
            var links = contributor.GetLinks(context).ToArray();
            Assert.Equal(new[] { "self", "next", "last" }, links.Select(link => link.Relation));
            Assert.Equal("third", links[2].Target.Parameters!["page_token"]);
        } finally {
            accessor.HttpContext = null;
        }
    }

    [CanonicalName("items/{item}")]
    private sealed class Item : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
    }
}
