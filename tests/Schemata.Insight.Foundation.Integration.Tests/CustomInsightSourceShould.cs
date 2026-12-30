using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Common;
using Schemata.Core;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Insight.Foundation.Drivers;
using Schemata.Insight.Skeleton;
using Schemata.Insight.Skeleton.Catalog;
using Schemata.Insight.Skeleton.Entities;
using Xunit;
using TableAttribute = System.ComponentModel.DataAnnotations.Schema.TableAttribute;

namespace Schemata.Insight.Foundation.Integration.Tests;

/// <summary>
///     Proves <c>UseInsight&lt;TInsightSource&gt;</c> closes the feature and database catalog on the
///     host-selected source entity, and that the catalog resolves and lists sources persisted
///     through EF Core and LinqToDB.
/// </summary>
[Trait("Layer", "Integration")]
public sealed class CustomInsightSourceShould
{
    [Fact]
    public async Task Default_Insight_Resolves_A_Persisted_Built_In_Source_And_Queries_Its_Rows() {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection().AddLogging();
        services.AddDbContextFactory<BuiltInDatabase>(options =>
            options.UseSqlite(connection).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataInsightSource, EfCoreRepository<BuiltInDatabase, SchemataInsightSource>>();
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseInsight(insight => {
            insight.UseDatabaseCatalog();
            insight.AddRepositorySource<SchemataInsightSource, SourceRow>("definitions", row => new() { Name = row.Name });
            insight.AddSourceDriver<RepositoryDriver>(RepositoryDriver.DriverName);
        });
        builder.Invoke(services);
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<BuiltInDatabase>();
        await database.Database.EnsureCreatedAsync();
        var descriptor = ResourceNameDescriptor.ForType<SchemataInsightSource>();
        Assert.Equal("InsightSource", descriptor.Singular);
        Assert.Equal("InsightSources", descriptor.Plural);
        Assert.Equal("insightSources", descriptor.Collection);

        var source = new SchemataInsightSource {
            Uid = Guid.NewGuid(), Name = "orders",
            Driver = RepositoryDriver.DriverName, Params = """{"binding":"definitions"}""",
        };
        source.CanonicalName = descriptor.Resolve(source);
        Assert.Equal("insightSources/orders", source.CanonicalName);

        database.Add(source);
        await database.SaveChangesAsync();

        var parsed = descriptor.ParseCanonicalName("insightSources/orders");
        Assert.NotNull(parsed);
        Assert.Equal("orders", parsed.Value.LeafName);

        var insight = scope.ServiceProvider.GetRequiredService<IInsightService>();
        var response = await insight.QueryAsync(new() {
            Sources = [new() { Alias = "s", Name = parsed.Value.LeafName }],
        }, null);
        Assert.Equal("orders", Assert.Single(response.Rows)["name"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resolve_And_List_The_Custom_Source_Through_The_Closed_Catalog(bool linq) {
        await using var host = await Host.CreateAsync(linq);

        using (var scope = host.Services.CreateScope()) {
            var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<CustomInsightSource>>();
            await mutation.CreateAsync(new() {
                Name   = "live_buyers",
                Driver = "repository",
                Params = """{"binding":"buyers","limit":9007199254740993}""",
            });
        }

        using (var scope = host.Services.CreateScope()) {
            var catalog = scope.ServiceProvider.GetServices<IInsightSourceCatalog>().First();
            var config = await catalog.ResolveAsync("live_buyers", CancellationToken.None);
            Assert.NotNull(config);
            Assert.Equal("repository", config.DriverName);
            Assert.Equal("buyers", config.Params["binding"]);
            Assert.Equal(9007199254740993L, config.Params["limit"]);

            Assert.Null(await catalog.ResolveAsync("missing", CancellationToken.None));
            Assert.Contains("live_buyers", await catalog.ListNamesAsync(CancellationToken.None));
        }
    }

    [Table("CustomInsightSources")]
    [CanonicalName("customInsightSources/{custom_insight_source}")]
    [Schemata.Abstractions.Entities.PrimaryKey(nameof(Uid))]
    public sealed class CustomInsightSource : SchemataInsightSource;

    public sealed class Database(DbContextOptions<Database> options) : DbContext(options)
    {
        public DbSet<CustomInsightSource> Sources { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder model) {
            // The CLR base type is concrete; map the selected type as its own root so the unselected
            // built-in source does not join the model.
            model.Entity<CustomInsightSource>().HasBaseType((Type?)null);
        }
    }

    public sealed class BuiltInDatabase(DbContextOptions<BuiltInDatabase> options) : DbContext(options)
    {
        public DbSet<SchemataInsightSource> Sources { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder model) =>
            model.Entity<SchemataInsightSource>().HasKey(source => source.Uid);
    }

    private sealed class SourceRow
    {
        public string? Name { get; set; }
    }

    public sealed class Connection(DataOptions options) : DataConnection(options);

    private sealed class Host(ServiceProvider services, string path) : IAsyncDisposable
    {
        public ServiceProvider Services => services;

        public static async Task<Host> CreateAsync(bool linq) {
            var path     = Path.Combine(Path.GetTempPath(), $"schemata-custom-insight-{Guid.NewGuid():N}.db");
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(TimeProvider.System);

            if (linq) {
                var mapping = new MappingSchema();
                mapping.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
                var options = new DataOptions().UseSQLite($"Data Source={path};Pooling=False").UseMappingSchema(mapping);
                services.AddSingleton<Func<Connection>>(_ => () => new(options));
                services.AddRepository<CustomInsightSource, LinqToDbRepository<Connection, CustomInsightSource>>();
                services.AddScoped<IUnitOfWork<Connection>, LinqToDbUnitOfWork<Connection>>();

                var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
                builder.UseInsight<CustomInsightSource>(insight => insight.UseDatabaseCatalog());
                builder.Invoke(services);

                using var connection = new Connection(options);
                connection.CreateTable<CustomInsightSource>(tableOptions: TableOptions.CreateIfNotExists);
            } else {
                services.AddDbContextFactory<Database>(options => options
                    .UseSqlite($"Data Source={path};Pooling=False")
                    .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
                services.AddRepository<CustomInsightSource, EfCoreRepository<Database, CustomInsightSource>>();
                services.AddScoped<IUnitOfWork<Database>, EfCoreUnitOfWork<Database>>();

                var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
                builder.UseInsight<CustomInsightSource>(insight => insight.UseDatabaseCatalog());
                builder.Invoke(services);
            }

            var root = services.BuildServiceProvider();
            if (!linq) {
                await using var database = await root.GetRequiredService<IDbContextFactory<Database>>().CreateDbContextAsync();
                await database.Database.EnsureCreatedAsync();
            }

            return new(root, path);
        }

        public async ValueTask DisposeAsync() {
            await services.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) {
                File.Delete(path);
            }
        }
    }
}
