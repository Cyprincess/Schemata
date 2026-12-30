using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;

namespace Schemata.Flow.Skeleton.Integration.Tests;

public sealed class FlowSourceQueryShould
{
    private const string BoundSource = "sources/archived";

    [Fact]
    public async Task A_Nested_Query_Cannot_See_The_Deleted_Row_Loaded_By_A_Flow_Binding() {
        var connectionString = $"Data Source=flow-source-{Guid.NewGuid():n};Mode=Memory;Cache=Shared;Pooling=False";
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContextFactory<SourceDb>(options => options.UseSqlite(connectionString));
        services.AddRepository<Source, EfCoreRepository<SourceDb, Source>>();
        services.AddScoped<NestedRead>();
        services.AddScoped<IRepositoryBuildQueryAdvisor<Source>>(sp => sp.GetRequiredService<NestedRead>());
        await using var provider = services.BuildServiceProvider();
        await using (var db = await provider.GetRequiredService<IDbContextFactory<SourceDb>>().CreateDbContextAsync()) {
            await db.Database.EnsureCreatedAsync();
            db.Set<Source>().Add(new Source {
                Name = "archived", CanonicalName = BoundSource, DeleteTime = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            });
            await db.SaveChangesAsync();
        }

        await using var scope = provider.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<Source>>();
        await using var work = repository.Begin();
        var execution = new FlowExecutionContext(work, scope.ServiceProvider) {
            CreateProcessAsync = (_, _) => throw new NotSupportedException(),
            CreateTokenAsync = (_, _) => throw new NotSupportedException(),
            PersistSnapshotAsync = (_, _) => throw new NotSupportedException(),
            FindSourceBinding = (_, _, name) => new() {
                Name = name, Source = BoundSource, SourceType = typeof(Source).FullName!,
            },
        };
        var task = new FlowTaskContext(new(), new() { CanonicalName = "processes/one" },
            new() { CanonicalName = "tokens/one" }, execution);
        var nested = scope.ServiceProvider.GetRequiredService<NestedRead>();

        var bound = await task.SourceAsync<Source>("source");

        Assert.Equal(BoundSource, bound.CanonicalName);
        Assert.NotNull(bound.DeleteTime);
        Assert.Null(Assert.Single(nested.Results));
    }

    private sealed class NestedRead : IRepositoryBuildQueryAdvisor<Source>
    {
        private bool _inside;

        public int Order => AdviceBuildQuerySoftDelete.DefaultOrder - 1;

        public List<Source?> Results { get; } = [];

        public async Task<AdviseResult> AdviseAsync(AdviceContext context, QueryContainer<Source> query, CancellationToken ct = default) {
            if (!_inside) {
                _inside = true;
                try {
                    Results.Add(await query.Repository.SingleOrDefaultAsync(rows => rows.Where(row => row.CanonicalName == BoundSource), ct));
                } finally {
                    _inside = false;
                }
            }
            return AdviseResult.Continue;
        }
    }

    public sealed class SourceDb(DbContextOptions<SourceDb> options) : DbContext(options)
    {
        public DbSet<Source> Sources => Set<Source>();
    }

    [CanonicalName("sources/{source}")]
    public sealed class Source : ICanonicalName, ISoftDelete
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
        public DateTime? DeleteTime { get; set; }
        public DateTime? PurgeTime { get; set; }
    }
}
