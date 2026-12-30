using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Foundation.Integration.Tests.Fixtures;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Tests.Fixtures;
using Xunit;

namespace Schemata.Push.Foundation.Integration.Tests;

public sealed class EfCorePushSubscriptionRecreateShould : PushSubscriptionRecreateShould
{
    protected override IPushSubscriptionFixture CreateFixture(
        bool nameAdvisor = true,
        bool blockCreate = false,
        bool blockUndelete = false,
        bool blockRemove = false
    ) {
        return new EfCorePushSubscriptionFixture(nameAdvisor, blockCreate, blockUndelete, blockRemove);
    }

    [Fact]
    public async Task Add_When_Another_Serializable_Add_Holds_The_Write_Lock_Surfaces_Aborted() {
        var gate = new FirstAddCommitGate();
        var timeout = TimeSpan.FromSeconds(10);
        await using var host = await ManagedPushHost.StartAsync(schema => schema.UsePush(),
            services => services.AddSingleton<IRepositoryAddAdvisor<SchemataPushSubscription>>(gate), independentConnections: true);
        var request = new AddPushSubscriptionRequest("users/one", "email", "primary");
        var parked = AddAsync();
        try {
            await gate.Holding.WaitAsync(timeout);
            await Assert.ThrowsAsync<AbortedException>(() => AddAsync().WaitAsync(timeout));
        } finally {
            gate.Release();
        }

        var committed = Assert.IsType<SchemataPushSubscription>(await parked.WaitAsync(timeout));
        Assert.Equal("users/one", committed.Owner);
        Assert.NotEqual(Guid.Empty, committed.BindingVersion);
        await using var scope = host.Services.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<IRepository<SchemataPushSubscription>>()
            .SingleOrDefaultAsync(query => query.Where(row => row.Owner == "users/one" && row.Provider == "email"
                                                          && row.ProviderKey == "primary"));
        Assert.NotNull(row);
        Assert.Equal(committed.Uid, row.Uid);
        Assert.Equal(committed.BindingVersion, row.BindingVersion);

        async Task<SchemataPushSubscription?> AddAsync() {
            await using var caller = host.Services.CreateAsyncScope();
            var services = caller.ServiceProvider;
            return await services.GetRequiredService<Schemata.Dispatch.IRequestHandler<AddPushSubscriptionRequest, SchemataPushSubscription?>>()
                .HandleAsync(request, new(services));
        }
    }
}
