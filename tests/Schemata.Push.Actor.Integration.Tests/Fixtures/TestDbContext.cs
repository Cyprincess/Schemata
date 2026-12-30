using Microsoft.EntityFrameworkCore;
using Schemata.Push.Skeleton.Entities;

namespace Schemata.Push.Actor.Integration.Tests.Fixtures;

public class TestDbContext<TSubscription>(DbContextOptions<TestDbContext<TSubscription>> options) : DbContext(options)
    where TSubscription : SchemataPushSubscription
{
    public DbSet<TSubscription> Subscriptions => Set<TSubscription>();
}