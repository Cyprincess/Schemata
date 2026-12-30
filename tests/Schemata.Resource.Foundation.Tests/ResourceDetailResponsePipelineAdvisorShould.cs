using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch;
using Schemata.Resource.Foundation.Advisors;
using Xunit;

namespace Schemata.Resource.Foundation.Tests;

[Trait("Layer", "Unit")]
public class ResourceDetailResponsePipelineAdvisorShould
{
    [Fact]
    public async Task Get_With_No_Detail_Leaves_The_Response_Empty() {
        var advisor = new ResourceGetResponsePipelineAdvisor<Dataset, DatasetDetail>();
        var context = new AdviceContext(Mock.Of<System.IServiceProvider>());
        var response = new GetResultBase<DatasetDetail>();
        var calls = 0;

        var result = await advisor.AdviseAsync(context, new(new(), null), _ => {
            calls++;
            return Task.FromResult(response);
        }, CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Same(response, result);
        Assert.Null(result.Detail);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("organizations/o/projects/p/datasets/d", "organizations/o/projects/p")]
    public async Task Get_Derives_Parent_From_The_Returned_Canonical_Name(string? canonical, string? expected) {
        var advisor = new ResourceGetResponsePipelineAdvisor<Dataset, DatasetDetail>();
        var context = new AdviceContext(Mock.Of<System.IServiceProvider>());
        var response = new GetResultBase<DatasetDetail> {
            Detail = new() { CanonicalName = canonical, Parent = "stale/parent" },
        };

        var result = await advisor.AdviseAsync(context, new(new(), null), _ => Task.FromResult(response), CancellationToken.None);

        Assert.Equal(expected, result.Detail?.Parent);
        Assert.Equal(canonical, result.Detail?.CanonicalName);
    }

    [Theory]
    [InlineData("organizations/o/projects/p/datasets/d", typeof(Dataset), "organizations/o/projects/p")]
    [InlineData("companies/c/divisions/d/records/r", typeof(ForeignEntity), "companies/c/divisions/d")]
    [InlineData("accounts/a", typeof(RootEntity), null)]
    public async Task Method_Response_Uses_Returned_Resource_Identity(string canonical, Type entity, string? parent) {
        var context = MethodResponseContext(canonical, entity);
        var response = new DatasetDetail { CanonicalName = canonical, Parent = "stale/parent" };
        var advisor = new ResourceMethodResponsePipelineAdvisor<Dataset, MethodRequest, DatasetDetail>();

        var result = await advisor.AdviseAsync(context,
            new("inspect", "organizations/other/projects/other/datasets/other", new(), null),
            _ => Task.FromResult(response), CancellationToken.None);

        Assert.Equal(canonical, result.CanonicalName);
        Assert.Equal(parent, result.Parent);
    }

    [Fact]
    public async Task Method_Response_Rejects_An_Unpaired_Prefix_Without_Repeating_The_Handler() {
        const string canonical = "unpaired/companies/c/divisions/d/records/r";
        var context = MethodResponseContext(canonical, null);
        var advisor = new ResourceMethodResponsePipelineAdvisor<Dataset, MethodRequest, DatasetDetail>();
        var calls = 0;

        await Assert.ThrowsAsync<InvalidArgumentException>(() => advisor.AdviseAsync(context,
            new("inspect", "organizations/o/projects/p/datasets/d", new(), null),
            _ => {
                calls++;
                return Task.FromResult(new DatasetDetail { CanonicalName = canonical });
            }, CancellationToken.None));

        Assert.Equal(1, calls);
    }

    private static AdviceContext MethodResponseContext(string canonical, Type? entity) {
        var resolver = new Mock<IResourceTypeResolver>(MockBehavior.Strict);
        resolver.Setup(r => r.Resolve(canonical)).Returns(entity);
        var services = new Mock<IServiceProvider>();
        services.Setup(sp => sp.GetService(typeof(IResourceTypeResolver))).Returns(resolver.Object);
        return new(services.Object);
    }

    [CanonicalName("companies/{company}/divisions/{division}/records/{record}")]
    public sealed class ForeignEntity : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
    }

    [CanonicalName("accounts/{account}")]
    public sealed class RootEntity : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
    }

    private sealed class MethodRequest : IRequest<DatasetDetail>;

    [CanonicalName("organizations/{organization}/projects/{project}/datasets/{dataset}")]
    public sealed class Dataset : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
    }

    public sealed class DatasetDetail : ICanonicalName, IChild
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
        public string? Parent { get; set; }
    }
}
