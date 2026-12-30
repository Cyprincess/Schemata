using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Core.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Linking;
using Schemata.Core.Linking;
using Schemata.Transport.Grpc.Linking;
using Schemata.Transport.Http.Linking;
using Xunit;

namespace Schemata.Transport.Grpc.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class GrpcLinkMetadataShould
{
    [Theory]
    [InlineData("title")]
    [InlineData("input")]
    [InlineData("unicode-title")]
    [InlineData("unicode-input")]
    [InlineData("tab-input")]
    public async Task Invalid_Ancillary_Metadata_Omits_Only_That_Link_And_Returns_Completed_Response(string invalid) {
        var valid = new DomainOperationTarget("valid");
        var bad = new DomainOperationTarget("bad");
        var contributor = new Mock<ILinkContributor>();
        contributor.Setup(value => value.GetLinks(It.IsAny<LinkContext>())).Returns(new[] {
            new SemanticLink("related", bad, invalid switch { "title" => "consumer\nlabel", "unicode-title" => "項目", _ => null }),
            new SemanticLink("self", valid),
        });
        var resolver = new Mock<IGrpcLinkTargetResolver>();
        resolver.Setup(value => value.Resolve(valid)).Returns(new GrpcLinkTarget("/service/Read", new Dictionary<string, string?> { ["name"] = "items/one" }));
        resolver.Setup(value => value.Resolve(bad)).Returns(new GrpcLinkTarget("/service/Read", new Dictionary<string, string?> {
            ["filter"] = invalid switch { "input" => "value=one\n", "unicode-input" => "value=項目", "tab-input" => "value=\tone", _ => "value=one" },
        }));
        using var services = new ServiceCollection().AddSingleton(resolver.Object)
            .AddSingleton<GrpcLinkProjector>().AddKeyedSingleton<ILinkContributor>(LinkTransports.Grpc, contributor.Object)
            .BuildServiceProvider();
        var context = TestServerCallContext.Create("/service/Read", "host", DateTime.MaxValue, new(),
            CancellationToken.None, "peer", null, null, _ => Task.CompletedTask, () => new(), _ => { });
        context.UserState["__HttpContext"] = new DefaultHttpContext { RequestServices = services };
        var completed = new object();
        var result = await new GrpcLinkMetadataInterceptor().UnaryServerHandler<object, object>(new(), context,
            (_, _) => Task.FromResult(completed));
        Assert.Same(completed, result);
        Assert.Equal(StatusCode.OK, context.Status.StatusCode);
        var link = Assert.Single(LinkHeader.Parse(Trailer(context.ResponseTrailers)));
        Assert.Equal("self", link.Rel);
        Assert.Equal("items/one", link.Extensions!["name"]);
    }

    [Fact]
    public async Task Project_Each_Registered_Contributor_Once_Into_The_Unary_Trailer() {
        var calls = new List<string>();
        var resolver = new Mock<IGrpcLinkTargetResolver>();
        resolver.Setup(value => value.Resolve(It.IsAny<DomainOperationTarget>()))
                .Returns(new GrpcLinkTarget("/service/Read", new Dictionary<string, string?>()));
        using var services = new ServiceCollection()
            .AddSingleton(calls)
            .AddSingleton(resolver.Object)
            .AddSingleton<GrpcLinkProjector>()
            .AddSchemataLinkContributor<SelfLink>()
            .AddSchemataLinkContributor<RelatedLink>()
            .AddSchemataLinkContributor<SelfLink>()
            .BuildServiceProvider();
        using var scope = services.CreateScope();
        var context = TestServerCallContext.Create("/service/Read", "host", DateTime.MaxValue, new(),
            CancellationToken.None, "peer", null, null, _ => Task.CompletedTask, () => new(), _ => { });
        context.UserState["__HttpContext"] = new DefaultHttpContext { RequestServices = scope.ServiceProvider };

        var response = await new GrpcLinkMetadataInterceptor().UnaryServerHandler<object, string>(new(), context,
            (_, _) => Task.FromResult("completed"));

        Assert.Equal("completed", response);
        Assert.Equal(["self", "related"], calls);
        Assert.Equal("</service/Read>; rel=\"self\", </service/Read>; rel=\"related\"", Trailer(context.ResponseTrailers));
    }

    private sealed class SelfLink(List<string> calls) : ILinkContributor
    {
        public IEnumerable<SemanticLink> GetLinks(LinkContext context) {
            calls.Add("self");
            return [new("self", new DomainOperationTarget("read"))];
        }
    }

    private sealed class RelatedLink(List<string> calls) : ILinkContributor
    {
        public IEnumerable<SemanticLink> GetLinks(LinkContext context) {
            calls.Add("related");
            return [new("related", new DomainOperationTarget("read"))];
        }
    }

    private static string Trailer(Metadata trailers) =>
        string.Join(", ", trailers.Where(entry => entry.Key == GrpcLinkMetadataInterceptor.TrailerName)
                                  .Select(entry => entry.Value));

}
