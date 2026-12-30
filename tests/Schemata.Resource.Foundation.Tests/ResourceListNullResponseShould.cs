using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Resource.Skeleton.Commands;
using Xunit;

namespace Schemata.Resource.Foundation.Tests;

public class ResourceListNullResponseShould
{
    [Fact]
    public async Task NullEntities_ReturnsContinuationResponse() {
        var advisor  = new ResourceListResponsePipelineAdvisor<Entity, Summary>();
        var ctx      = new AdviceContext(Mock.Of<IServiceProvider>());
        var envelope = new ListResourceQueryRequest<Entity, Summary>(new(), null);
        var response = new ListResultBase<Entity, Summary> { Entities = null, TotalSize = 5 };
        var calls    = 0;

        var result = await advisor.AdviseAsync(ctx, envelope, _ => {
            calls++;
            return Task.FromResult(response);
        }, CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Same(response, result);
        Assert.Null(result.Entities);
        Assert.Equal(5, result.TotalSize);
    }

    [CanonicalName("tenants/{tenant}/hosts/{host}")]
    private sealed class Entity : ICanonicalName
    {
        public string? CanonicalName { get; set; }
        public string? Name { get; set; }
    }

    private sealed class Summary : ICanonicalName, IChild
    {
        public string? CanonicalName { get; set; }
        public string? Name { get; set; }
        public string? Parent { get; set; }
    }
}
