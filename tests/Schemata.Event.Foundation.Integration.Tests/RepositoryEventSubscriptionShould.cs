using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Event.Foundation.Entities;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.Skeleton;
using Xunit;

namespace Schemata.Event.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class RepositoryEventSubscriptionShould
{
    [Fact]
    public async Task Reloaded_Subscriptions_Match_Both_Ordinal_Correlation_Values_And_Project_Tokens() {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContextFactory<SubscriptionDbContext>(options => options.UseSqlite(connection)
                                                                   .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());

        services.AddRepository<SchemataEventSubscription, EfCoreRepository<SubscriptionDbContext, SchemataEventSubscription>>();
        await using var provider = services.BuildServiceProvider();
        await using (var db = await provider.GetRequiredService<IDbContextFactory<SubscriptionDbContext>>().CreateDbContextAsync()) {
            await db.Database.EnsureCreatedAsync();
            await db.Subscriptions.AddAsync(new() {
                Uid = Guid.NewGuid(), Name = "subscription", CanonicalName = "event-subscriptions/subscription",
                SubscriptionId = "flow:processes/p1:wait:processes/p1/tokens/t1", Kind = "flow", Element = "wait", EventType = "payment",
                Target = "processes/p1", Token = "processes/p1/tokens/t1",
                CorrelationFilter = new() { ["order"] = "o-1", ["tenant"] = "t-2" },
            });
            await db.Subscriptions.AddAsync(new() {
                Uid = Guid.NewGuid(), Name = "other-subscription", CanonicalName = "event-subscriptions/other-subscription",
                SubscriptionId = "flow:processes/p1:wait:processes/p1/tokens/t1", Kind = "flow", Element = "wait",
                EventType = "payment", Target = "processes/p1", Token = "processes/p1/tokens/t2",
                CorrelationFilter = new() { ["order"] = "o-1", ["tenant"] = "t-2" },
            });
            await db.SaveChangesAsync();
        }

        await using var index = connection.CreateCommand();
        index.CommandText = """
            SELECT EXISTS (
                SELECT 1
                FROM pragma_index_list('SchemataEventSubscriptions') AS idx
                WHERE idx."unique" = 0 AND idx.partial = 0
                  AND (SELECT count(*) FROM pragma_index_info(idx.name)) = 1
                  AND EXISTS (SELECT 1 FROM pragma_index_info(idx.name) WHERE name = 'SubscriptionId')
            )
            """;
        Assert.Equal(1L, Assert.IsType<long>(await index.ExecuteScalarAsync()));

        await using var scope = provider.CreateAsyncScope();
        var source = new RepositoryEventSubscriptionSource(scope.ServiceProvider.GetRequiredService<IRepository<SchemataEventSubscription>>());
        var group = new EventConsumptionScope("payments", new HashSet<string>(StringComparer.Ordinal) { "flow" });
        var matches = await source.MatchAsync(group, "payment", new Dictionary<string, string> { ["order"] = "o-1", ["tenant"] = "t-2" });
        Assert.Equal(new[] { "processes/p1/tokens/t1", "processes/p1/tokens/t2" }, matches.Select(match => match.Token).Order());
        Assert.All(matches, match => Assert.Equal(("flow:processes/p1:wait:processes/p1/tokens/t1", "flow", "payment", "processes/p1", "wait"),
            (match.SubscriptionId, match.Kind, match.EventType, match.Target, match.Element)));
        Assert.Empty(await source.MatchAsync(group, "payment", new Dictionary<string, string> { ["order"] = "o-1" }));
        Assert.Empty(await source.MatchAsync(group, "payment", new Dictionary<string, string> { ["order"] = "o-1", ["tenant"] = "T-2" }));
        Assert.Empty(await source.MatchAsync(group, "payment", new Dictionary<string, string> { ["order"] = "o-9", ["tenant"] = "t-2" }));
    }

    private sealed class SubscriptionDbContext(DbContextOptions<SubscriptionDbContext> options) : DbContext(options)
    {
        public DbSet<SchemataEventSubscription> Subscriptions { get; set; } = null!;
    }
}
