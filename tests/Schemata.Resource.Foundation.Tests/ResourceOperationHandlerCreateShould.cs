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
public class ResourceOperationHandlerCreateShould
{
    [Fact]
    public async Task Standalone_Create_Commits_And_Returns_The_Detail_Without_A_Dispatch_Execution() {
        const string name = "widgets/w1";
        var request = new Widget { Name = "w1", RequestId = "req-1" };
        var entity = new Widget { Name = "w1" };
        var transaction = new Mock<IUnitOfWork>();
        transaction.Setup(t => t.CommitAsync(CancellationToken.None)).Returns(Task.CompletedTask);
        var repository = new Mock<IRepository<Widget>>(MockBehavior.Strict);
        repository.Setup(r => r.Begin(null)).Returns(transaction.Object);
        var mapper = new Mock<ISimpleMapper>(MockBehavior.Strict);
        mapper.Setup(m => m.Map<Widget, Widget>(request)).Returns(entity);
        mapper.Setup(m => m.Map<Widget, Widget>(entity)).Returns(new Widget { CanonicalName = name });
        var mutation = new Mock<IResourceMutation<Widget>>();
        mutation.Setup(m => m.CreateAsync(entity, transaction.Object, CancellationToken.None))
            .ReturnsAsync(MutationResult.Applied);
        using var services = new ServiceCollection().AddSingleton(mutation.Object).BuildServiceProvider();
        var handler = new ResourceOperationHandler<Widget, Widget, Widget, Widget>(services, repository.Object, mapper.Object);

        var result = await handler.CreateAsync(request, null, new(services), CancellationToken.None);

        Assert.Equal(name, result.Detail?.CanonicalName);
        transaction.Verify(t => t.CommitAsync(CancellationToken.None), Times.Once);
    }

    [CanonicalName("widgets/{widget}")]
    public sealed class Widget : ICanonicalName, IRequestIdentification
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
        public string? RequestId { get; set; }
    }
}
