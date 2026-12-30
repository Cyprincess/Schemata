using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Flow.Foundation.Integration.Tests.Fixtures;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;
using TenantFlowRunner = Schemata.Flow.Foundation.IFlowRunner<
    Schemata.Flow.Foundation.Integration.Tests.Fixtures.TenantProcess,
    Schemata.Flow.Foundation.Integration.Tests.Fixtures.TenantProcessToken>;

namespace Schemata.Flow.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class FlowTenantRepositoryShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Same_Business_Key_Admits_One_Custom_Process_Per_Host_Or_Tenant_Partition(bool linq) {
        var fixture = new TenantFlowFixture(linq);
        var lifecycle = (IAsyncLifetime)fixture;
        var partitions = new Guid?[] { Guid.NewGuid(), Guid.NewGuid(), null };
        const string key = "shared-flow-key";
        try {
            await lifecycle.InitializeAsync();
            using (var setup = fixture.CreateScope()) {
                await setup.ServiceProvider.GetRequiredService<IProcessRegistry>().RegisterAsync<IdempotencyProcess>();
            }

            var admitted = new TenantProcess[partitions.Length];
            for (var i = 0; i < partitions.Length; i++) {
                await using var scope = await fixture.EnterTenantAsync(partitions[i]);
                var runner = scope.ServiceProvider.GetRequiredService<TenantFlowRunner>();
                admitted[i] = await runner.StartAsync(nameof(IdempotencyProcess), new() { IdempotencyKey = key });
            }
            Assert.Equal(partitions.Length, admitted.Select(process => process.Uid).Distinct().Count());

            for (var i = 0; i < partitions.Length; i++) {
                await using (var scope = await fixture.EnterTenantAsync(partitions[i])) {
                    var runner = scope.ServiceProvider.GetRequiredService<TenantFlowRunner>();
                    await Assert.ThrowsAsync<AlreadyExistsException>(() => runner.StartAsync(
                        nameof(IdempotencyProcess), new() { IdempotencyKey = key }).AsTask());
                }

                await using var reader = await fixture.EnterTenantAsync(partitions[i]);
                var repository = reader.ServiceProvider.GetRequiredService<IRepository<TenantProcess>>();
                var process = Assert.Single(await repository.ListAsync(query => query.Where(row => row.IdempotencyKey == key)).ToListAsync());
                Assert.Equal(admitted[i].Uid, process.Uid);
                Assert.Equal(partitions[i], process.TenantUid);
                Assert.Equal(nameof(IdempotencyProcess), process.DefinitionName);
            }
        } finally {
            await lifecycle.DisposeAsync();
        }
    }
}
