using System;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Core.Building;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Expressions.Aip;
using Schemata.Expressions.Cel;
using Schemata.Expressions.Order;
using Schemata.Expressions.Skeleton;
using Schemata.Mapping.Mapster;
using Schemata.Resource.Foundation;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public class PurgeExecutionShould
{
    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 205)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 205)]
    public async Task Force_Physically_Removes_Matching_Trash_And_Preserves_Other_Rows(bool linq, int count) {
        await using var database = new Database(linq);
        await database.SeedAsync(count);
        await ExecuteAsync(database.Services, true, CancellationToken.None);
        Assert.Equal(["folders/other/items/deleted", "folders/owner/items/live"], await database.ReadAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Preview_Reports_Eligible_Rows_Without_Mutating_Them(bool linq) {
        await using var database = new Database(linq);
        await database.SeedAsync(205);
        var before = await database.ReadAsync();
        var response = await ExecuteAsync(database.Services, false, CancellationToken.None);
        Assert.Equal(205, response.PurgeCount);
        Assert.All(response.PurgeSample, name => Assert.StartsWith("folders/owner/items/deleted-", name));
        Assert.Equal(before, await database.ReadAsync());
    }

    [Theory]
    [InlineData(false, 1, false)]
    [InlineData(true, 1, false)]
    [InlineData(false, 103, false)]
    [InlineData(true, 103, false)]
    [InlineData(false, 1, true)]
    [InlineData(true, 1, true)]
    [InlineData(false, 103, true)]
    [InlineData(true, 103, true)]
    public async Task Roll_Back_All_Physical_Removals_After_Failure_Or_Cancellation(bool linq, int stop, bool cancel) {
        await using var database = new Database(linq);
        await database.SeedAsync(205);
        var before = await database.ReadAsync();
        using var cancellation = new CancellationTokenSource();
        database.Fault.Stop = stop;
        database.Fault.Cancellation = cancel ? cancellation : null;
        if (cancel) {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExecuteAsync(database.Services, true, cancellation.Token));
        } else {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteAsync(database.Services, true, cancellation.Token));
            Assert.Equal("purge mutation fault", error.Message);
        }
        var expected = stop <= 100
            ? before
            : before.Where(name => !name.StartsWith("folders/owner/items/deleted-00", StringComparison.Ordinal)).ToArray();
        Assert.Equal(expected, await database.ReadAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Advance_Past_Advisor_Blocked_Rows_Without_Bypassing_Their_Policy(bool linq) {
        await using var database = new Database(linq);
        await database.SeedAsync(205);
        database.Fault.Block = true;
        var before = await database.ReadAsync();
        await ExecuteAsync(database.Services, true, CancellationToken.None);
        Assert.Equal(before, await database.ReadAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lists_With_Native_Superset_And_Residual_Semantics_On_Both_Providers(bool linq) {
        await using var database = new Database(linq);
        await database.SeedFiltersAsync();
        using var scope = database.Services.CreateScope();
        var services = scope.ServiceProvider;
        var repository = services.GetRequiredService<IRepository<Item>>();
        var handler = new ResourceOperationHandler<Item, Item, Item, Item>(services, repository, new SimpleMapper(new()));
        var request = new ListRequest {
            Parent = "folders/owner", ShowDeleted = true, Language = "cel", OrderBy = "age", PageSize = 1,
            Filter = "age >= 20 && age / score > 1",
        };
        var first = await handler.ListAsync(request, null, new(services), default);
        Assert.Equal("private", Assert.Single(first.Entities!).Name);
        Assert.Equal(2, first.TotalSize);
        Assert.NotNull(first.NextPageToken);

        request.PageToken = first.NextPageToken;
        var second = await handler.ListAsync(request, null, new(services), default);
        Assert.Equal("supplementary", Assert.Single(second.Entities!).Name);
        Assert.Null(second.NextPageToken);

        request.PageToken = null;
        request.Filter = "age / score > 1";
        await Assert.ThrowsAsync<FailedPreconditionException>(() => handler.ListAsync(request, null, new(services), default));

        request.PageSize = 5;
        request.Filter = "age >= 20 && label < '\U00010000'";
        var unicode = await handler.ListAsync(request, null, new(services), default);
        Assert.Equal(new[] { "private", "missing", "other" }, unicode.Entities!.Select(row => row.Name));

        request.Language = "aip";
        request.Filter = "age >= 20 AND label < '\uE000'";
        var ordinal = await handler.ListAsync(request, null, new(services), default);
        Assert.Equal(new[] { "supplementary", "missing" }, ordinal.Entities!.Select(row => row.Name));

        request.Filter = "age >= 20 AND local_age = 21";
        var local = await handler.ListAsync(request, null, new(services), default);
        Assert.Equal("private", Assert.Single(local.Entities!).Name);

        request.Filter = "score = null";
        var nullable = await handler.ListAsync(request, null, new(services), default);
        Assert.Equal("missing", Assert.Single(nullable.Entities!).Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Purge_Rejects_Residual_Predicates_And_Preserves_Store_Faults(bool linq) {
        await using var database = new Database(linq);
        await database.SeedFiltersAsync();
        var original = await database.ReadAsync();
        var selected = await ExecuteAsync(database.Services, false, default, "age = 20", "aip");
        Assert.Equal(1, selected.PurgeCount);
        Assert.Equal("folders/owner/items/private", Assert.Single(selected.PurgeSample));

        await Assert.ThrowsAsync<ValidationException>(() =>
            ExecuteAsync(database.Services, true, default, "age / score > 1", "cel"));
        Assert.Equal(original, await database.ReadAsync());

        using var scope = database.Services.CreateScope();
        var services = scope.ServiceProvider;
        var repository = services.GetRequiredService<IRepository<Item>>();
        var failure = new ArgumentException("query advisor failed");
        database.Fault.QueryFailure = failure;
        Assert.Same(failure, await Assert.ThrowsAsync<ArgumentException>(() =>
            ExecuteAsync(database.Services, false, default, "age = 20", "aip")));

        var handler = new ResourceOperationHandler<Item, Item, Item, Item>(services, repository, new SimpleMapper(new()));
        Assert.Same(failure, await Assert.ThrowsAsync<ArgumentException>(() => handler.ListAsync(new() {
            Parent = "folders/owner", Filter = "age = 20", Language = "aip",
        }, null, new(services), default)));
    }

    private static async Task<PurgeResponse> ExecuteAsync(IServiceProvider services, bool force, CancellationToken ct,
        string filter = "*", string? language = null
    ) {
        using var scope = services.CreateScope();
        var job = ActivatorUtilities.CreateInstance<PurgeJob<Item>>(scope.ServiceProvider);
        var execution = new SchemataJobExecution();
        await job.ExecuteAsync(new JobContext {
            ArgsJson = JsonSerializer.Serialize(new PurgeOperationArgs { Filter = filter, Language = language, Parent = "folders/owner", Force = force }, SchemataJson.Default),
            Execution = execution,
        }, ct);
        return JsonSerializer.Deserialize<PurgeResponse>(execution.Output!, SchemataJson.Default)!;
    }

    private sealed class Fault : IRepositoryRemoveAdvisor<Item>, IRepositoryBuildQueryAdvisor<Item>
    {
        private int _calls;
        public int Order => 0;
        public int Stop { get; set; }
        public bool Block { get; set; }
        public CancellationTokenSource? Cancellation { get; set; }
        public Exception? QueryFailure { get; set; }
        public Task<AdviseResult> AdviseAsync(AdviceContext context, QueryContainer<Item> query, CancellationToken ct) =>
            QueryFailure is { } failure ? Task.FromException<AdviseResult>(failure) : Task.FromResult(AdviseResult.Continue);
        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<Item> repository, Item row, MutationOptions options, CancellationToken ct) {
            if (++_calls == Stop) {
                if (Cancellation is null) throw new InvalidOperationException("purge mutation fault");
                Cancellation.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            return Task.FromResult(Block ? AdviseResult.Block : AdviseResult.Continue);
        }
    }

    private sealed class Database : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        public ServiceProvider Services { get; }
        public Fault Fault { get; } = new();
        public Database(bool linq) {
            var connection = $"Data Source=purge-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            _connection = new(connection);
            _connection.Open();
            var services = new ServiceCollection();
            services.AddSchemataJsonSerializer(_ => { });
            if (linq) {
                var mapping = new MappingSchema();
                mapping.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
                var options = new DataOptions().UseSQLite(connection).UseMappingSchema(mapping);
                services.AddSingleton<Func<PurgeConnection>>(_ => () => new(options));
                services.AddRepository<Item, LinqToDbRepository<PurgeConnection, Item>>();
                using var db = new PurgeConnection(options);
                db.CreateTable<Item>();
            } else {
                services.AddDbContextFactory<PurgeContext>(options => options.UseSqlite(connection).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
                services.AddRepository<Item, EfCoreRepository<PurgeContext, Item>>();
            }
            services.AddSingleton<IRepositoryRemoveAdvisor<Item>>(Fault);
            services.AddSingleton<IRepositoryBuildQueryAdvisor<Item>>(Fault);
            services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            services.AddAipExpressions();
            services.AddCelExpressions();
            services.AddOrderExpressions();
            services.Configure<SchemataResourceOptions>(options => {
                options.TotalSize = TotalSizeMode.Exact;
                options.Expressions.Filtering = FilteringMode.Residual;
                options.Expressions.MaxResidualScanRows = 5;
                options.Expressions.Enable("aip");
                options.Expressions.Enable("cel");
            });
            Services = services.BuildServiceProvider();
            if (!linq) {
                using var db = Services.GetRequiredService<IDbContextFactory<PurgeContext>>().CreateDbContext();
                db.Database.EnsureCreated();
            }
        }

        public async Task SeedAsync(int count) {
            using var scope = Services.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<Item>>();
            {
                for (var i = 0; i < count; i++) {
                    await repository.AddAsync(new() { Folder = "owner", Name = $"deleted-{i:D4}", DeleteTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc) }, default, new MutationOptions(IgnoreSoftDelete: true));
                }
                await repository.AddAsync(new() { Folder = "other", Name = "deleted", DeleteTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc) }, default, new MutationOptions(IgnoreSoftDelete: true));
                await repository.AddAsync(new() { Folder = "owner", Name = "live" });
                await repository.CommitAsync();
            }
        }

        public async Task SeedFiltersAsync() {
            using var scope = Services.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<Item>>();
            foreach (var (name, age, score, label) in new (string, int, int?, string?)[] {
                         ("low", 10, 0, "A"), ("private", 20, 2, "\uE000"), ("supplementary", 30, 3, "\U00010000"),
                         ("zero", 40, 0, null), ("missing", 50, null, "z"), ("other", 60, 40, "\uE000"),
                     }) {
                await repository.AddAsync(new() {
                    Folder = "owner", Name = name, Age = age, Score = score, Label = label,
                    DeleteTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                }, default, new MutationOptions(IgnoreSoftDelete: true));
            }
            await repository.CommitAsync();
        }

        public async Task<string[]> ReadAsync() {
            using var scope = Services.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<Item>>();
            return (await repository.ListAsync(q => q.Select(row => row.CanonicalName!), default, new QueryOptions(IgnoreSoftDelete: true)).ToListAsync()).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        }

        public async ValueTask DisposeAsync() {
            await Services.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    [System.ComponentModel.DataAnnotations.Schema.Table("PurgeItems")]
    [CanonicalName("folders/{folder}/items/{item}")]
    [Schemata.Abstractions.Entities.PrimaryKey(nameof(Uid))]
    public sealed class Item : IIdentifier, ICanonicalName, ISoftDelete
    {
        public Guid Uid { get; set; }
        public string? Folder { get; set; }
        public int Age { get; set; }
        public int? Score { get; set; }
        public string? Label { get; set; }
        [NotMapped] public int LocalAge => Age + 1;
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
        public DateTime? DeleteTime { get; set; }
        public DateTime? PurgeTime { get; set; }
    }

    public sealed class PurgeContext(DbContextOptions<PurgeContext> options) : DbContext(options)
    {
        public DbSet<Item> Items { get; set; } = null!;
    }

    private sealed class PurgeConnection(DataOptions options) : DataConnection(options);
}
