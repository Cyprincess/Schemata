using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Entity.Repository;
using Schemata.Mapping.Skeleton;
using Xunit;

namespace Schemata.Resource.Foundation.Tests;

[Trait("Layer", "Unit")]
public class ResourceOperationHandlerUpdateShould
{
    [Fact]
    public async Task Explicit_Empty_Mask_Requires_Neither_A_Write_Unit_Nor_A_Request_Mapping() {
        var loaded = new Widget { Name = "w", CanonicalName = "widgets/w", Value = "current" };
        var detail = new Widget { Name = "w", CanonicalName = "widgets/w", Value = "current" };
        var repository = new Mock<IRepository<Widget>>(MockBehavior.Strict);
        repository.Setup(r => r.SingleOrDefaultAsync(It.IsAny<Func<IQueryable<Widget>, IQueryable<Widget>>>(),
                CancellationToken.None, new QueryOptions(IgnoreSoftDelete: true)))
            .Returns(new ValueTask<Widget?>(loaded));
        var mapper = new Mock<ISimpleMapper>(MockBehavior.Strict);
        mapper.Setup(m => m.Map<Widget, Widget>(loaded)).Returns(detail);
        using var scope = new ServiceCollection().BuildServiceProvider();
        var handler = new ResourceOperationHandler<Widget, Widget, Widget, Widget>(scope, repository.Object, mapper.Object);

        var result = await handler.UpdateAsync("widgets/w", new() { UpdateMask = "", Value = "unused" }, null, new(scope), default);

        Assert.Equal(("widgets/w", "current"), (result.Detail?.CanonicalName, result.Detail?.Value));
        Assert.Equal("current", loaded.Value);
    }

    [CanonicalName("widgets/{widget}")]
    public sealed class Widget : ICanonicalName, IUpdateMask
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
        public string? UpdateMask { get; set; }
        public string? Value { get; set; }
    }
}
