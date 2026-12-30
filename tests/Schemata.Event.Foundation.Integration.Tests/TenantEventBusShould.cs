using System;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Event.Skeleton;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Xunit;
using static Schemata.TestFixtures.TenantEventFixture;

namespace Schemata.Event.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class TenantEventBusShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Event_Bus_Resolves_And_Disposes_Tenant_Subscriber_Under_Captured_Identity(bool fail) {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var (root, uid, observations) = await CreateAsync(connection, fail);
        await using var ownedRoot = root;
        await using var sender = await root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>().CreateAsync(new(uid));
        var bus = sender.ServiceProvider.GetRequiredService<IEventBus>();
        if (fail) {
            var failure = await Assert.ThrowsAsync<AggregateException>(() => bus.PublishAsync(new Notice()));
            Assert.Equal(new[] { observations.HandlerFailure, observations.CleanupFailure }, failure.Flatten().InnerExceptions);
        } else {
            await bus.PublishAsync(new Notice());
        }

        Assert.Equal((uid, (Guid?)uid), Assert.Single(observations.Handled));
        Assert.Equal((uid, (Guid?)uid), Assert.Single(observations.Disposed));
    }
}
