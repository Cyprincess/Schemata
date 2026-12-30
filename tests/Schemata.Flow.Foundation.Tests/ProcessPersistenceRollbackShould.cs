using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton.Entities;
using Xunit;

namespace Schemata.Flow.Foundation.Tests;

public sealed class ProcessPersistenceRollbackShould
{
    [Fact]
    public async Task Roll_Back_Unit_Of_Work_When_Flow_Work_Fails() {
        var uow = new Mock<IUnitOfWork>();
        var processes = new Mock<IRepository<SchemataProcess>>();
        var tokens = new Mock<IRepository<SchemataProcessToken>>();
        var transitions = new Mock<IRepository<SchemataProcessTransition>>();
        var sources = new Mock<IRepository<SchemataProcessSource>>();
        var compensations = new Mock<IRepository<SchemataProcessCompensation>>();
        processes.Setup(r => r.Begin(It.IsAny<System.Data.IsolationLevel?>())).Returns(uow.Object);
        var services = new ServiceCollection()
                      .AddSingleton(processes.Object)
                      .AddSingleton(tokens.Object)
                      .AddSingleton(transitions.Object)
                      .AddSingleton(sources.Object)
                      .AddSingleton(compensations.Object)
                      .BuildServiceProvider();
        var persistence = new ProcessPersistence<SchemataProcess, SchemataProcessToken, SchemataProcessTransition, SchemataProcessCompensation, SchemataProcessSource>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => persistence.ExecuteAsync(
            services,
            static (_, _) => throw new InvalidOperationException("stock update failed"),
            CancellationToken.None));

        uow.Verify(x => x.RollbackAsync(It.IsAny<CancellationToken>()), Times.Once);
        uow.Verify(x => x.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }
}
