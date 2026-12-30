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
using Schemata.Abstractions.Errors;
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
using Schemata.Resource.Skeleton;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Resource.Foundation.Integration.Tests;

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
        var eligible = before.Where(name => name.StartsWith("folders/owner/items/deleted-", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(100, response.PurgeSample.Count);
        Assert.Equal(100, response.PurgeSample.Distinct(StringComparer.Ordinal).Count());
        Assert.All(response.PurgeSample, name => Assert.Contains(name, eligible));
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
    public async Task Lists_With_A_Null_Cel_Map_Key_Only_When_The_Other_Operand_Matches(bool linq) {
        await using var database = new Database(linq);
        await database.SeedFiltersAsync();
        using var scope = database.Services.CreateScope();
        var services = scope.ServiceProvider;
        var repository = services.GetRequiredService<IRepository<Item>>();
        var handler = new ResourceOperationHandler<Item, Item, Item, Item>(services, repository, new SimpleMapper(new()));
        var request = new ListRequest {
            Parent = "folders/owner", ShowDeleted = true, Language = "cel", OrderBy = "age", PageSize = 5,
            Filter = "age >= 20 && (label in {'z': 1} || age == 40)",
        };

        var masked = await handler.ListAsync(request, null, new(services), default);

        Assert.Equal(new[] { "zero", "missing" }, masked.Entities!.Select(row => row.Name));
        Assert.Equal(2, masked.TotalSize);

        request.Filter = "age >= 20 && !(label in {'z': 1})";

        var unmasked = await handler.ListAsync(request, null, new(services), default);

        Assert.Equal(new[] { "private", "supplementary", "other" }, unmasked.Entities!.Select(row => row.Name));
        Assert.Equal(3, unmasked.TotalSize);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lists_The_Authorized_Residual_Matches_Before_Paging_And_Counting(bool linq) {
        await using var database = new Database(linq);
        await database.SeedSelectionAsync();
        database.Fault.DeniedName = "denied";
        using var scope = database.Services.CreateScope();
        var services = scope.ServiceProvider;
        var repository = services.GetRequiredService<IRepository<Item>>();
        var handler = new ResourceOperationHandler<Item, Item, Item, Item>(services, repository, new SimpleMapper(new()));
        var request = new ListRequest {
            Parent = "folders/owner", ShowDeleted = true, Language = "cel", OrderBy = "age", PageSize = 1,
            Filter = "age >= 20 && age < 30 && label.matches('^Ada$')",
        };

        var first = await handler.ListAsync(request, null, new(services), default);
        Assert.Equal(Id(5), Assert.Single(first.Entities!).Uid);
        Assert.Equal(2, first.TotalSize);
        Assert.NotNull(first.NextPageToken);

        request.PageToken = first.NextPageToken;
        var second = await handler.ListAsync(request, null, new(services), default);
        Assert.Equal(Id(6), Assert.Single(second.Entities!).Uid);
        Assert.Equal(2, second.TotalSize);
        Assert.Null(second.NextPageToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lists_Fully_Prepared_Results_Beyond_The_Residual_Budget(bool linq) {
        await using var database = new Database(linq);
        await database.SeedSelectionAsync();
        database.Fault.DeniedName = "denied";
        using var scope = database.Services.CreateScope();
        var services = scope.ServiceProvider;
        var repository = services.GetRequiredService<IRepository<Item>>();
        var handler = new ResourceOperationHandler<Item, Item, Item, Item>(services, repository, new SimpleMapper(new()));

        var native = await handler.ListAsync(new() {
            Parent = "folders/owner", ShowDeleted = true, Language = "cel", OrderBy = "age", PageSize = 10,
            Filter = "age >= 10",
        }, null, new(services), default);
        Assert.Equal(new[] { Id(8), Id(3), Id(4), Id(7), Id(5), Id(6) }, native.Entities!.Select(row => row.Uid));
        Assert.Equal(6, native.TotalSize);
        Assert.Null(native.NextPageToken);
    }

    [Fact]
    public async Task List_Evaluates_The_Original_Filter_When_No_Split_Is_Available() {
        await using var database = new Database(false, services => {
            services.Remove(services.Single(descriptor =>
                descriptor.ServiceType == typeof(IExpressionPushdownPlanner) && Equals(descriptor.ServiceKey, "cel")));
            services.Configure<SchemataResourceOptions>(options => options.Expressions.MaxResidualScanRows = 8);
        });
        await database.SeedSelectionAsync();
        database.Fault.DeniedName = "denied";
        using var scope = database.Services.CreateScope();
        var services = scope.ServiceProvider;
        var repository = services.GetRequiredService<IRepository<Item>>();
        var handler = new ResourceOperationHandler<Item, Item, Item, Item>(services, repository, new SimpleMapper(new()));

        var result = await handler.ListAsync(new() {
            Parent = "folders/owner", ShowDeleted = true, Language = "cel", OrderBy = "age",
            Filter = "age >= 20 && label == 'Ada'",
        }, null, new(services), default);

        Assert.Equal(new[] { Id(5), Id(6) }, result.Entities!.Select(row => row.Uid));
        Assert.Equal(2, result.TotalSize);
        Assert.Null(result.NextPageToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Force_Reselects_Current_Eligible_Tombstones_After_Preview(bool linq) {
        await using var database = new Database(linq);
        await database.SeedSelectionAsync();
        database.Fault.DeniedName = "denied";
        const string filter = "age >= 20 AND score != null";
        var allIds = Enumerable.Range(1, 8).Select(Id).ToArray();

        var preview = await ExecuteAsync(database.Services, false, default, filter, "aip");
        Assert.Equal(2, preview.PurgeCount);
        Assert.Equal(new[] { "folders/owner/items/match-a", "folders/owner/items/match-b" },
            preview.PurgeSample.Order(StringComparer.Ordinal));
        Assert.Equal(allIds, await database.ReadUidsAsync());

        await database.ChangeAgeAsync(Id(6), 10);
        var forced = await ExecuteAsync(database.Services, true, default, filter, "aip");

        Assert.Equal(1, forced.PurgeCount);
        Assert.Empty(forced.PurgeSample);
        Assert.Equal(new[] { Id(1), Id(2), Id(3), Id(4), Id(6), Id(7), Id(8) }, await database.ReadUidsAsync());
    }

    [Fact]
    public async Task List_Estimated_UsesFilteredScopeBeforePagination() {
        var estimator = new SelectionEstimator();
        await using var database = new Database(false, services => {
            services.AddSingleton<IEfCoreCountEstimator<PurgeContext>>(estimator);
            services.Configure<SchemataResourceOptions>(options => options.TotalSize = TotalSizeMode.Estimated);
        });
        await database.SeedSelectionAsync();
        using var scope = database.Services.CreateScope();
        var services = scope.ServiceProvider;
        var repository = services.GetRequiredService<IRepository<Item>>();
        var handler = new ResourceOperationHandler<Item, Item, Item, Item>(services, repository, new SimpleMapper(new()));

        var result = await handler.ListAsync(new() {
            Parent = "folders/owner", ShowDeleted = true, Filter = "age >= 24 AND score != null", Language = "aip",
            OrderBy = "age", PageSize = 1, Skip = 1,
        }, null, new(services), default);

        Assert.Equal(new[] { Id(5), Id(6) }, estimator.Selected);
        Assert.Equal(20, result.TotalSize);
        Assert.Equal(Id(6), Assert.Single(result.Entities!).Uid);
        Assert.Null(result.NextPageToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Force_Purges_Only_Proven_Text_Selections(bool converted) {
        await using var database = new Database(true, configureMapping: converted
            ? mapping => mapping.SetConvertExpression<string, string>(label => label.TrimEnd(), conversionType: ConversionType.FromDatabase)
            : null);
        await database.SeedSelectionAsync();
        const string filter = "label != 'Ada' AND age >= 20 AND age <= 23";

        if (converted) {
            var error = await Assert.ThrowsAsync<ValidationException>(() => ExecuteAsync(database.Services, true, default, filter, "aip"));
            var violation = Assert.Single(Assert.Single(error.Details!.OfType<BadRequestDetail>()).FieldViolations!);
            Assert.Equal("filter", violation.Field);
            Assert.Equal(ResourceResources.INVALID_FILTER, violation.Reason);
            Assert.Equal(Enumerable.Range(1, 8).Select(Id), await database.ReadUidsAsync());
        } else {
            var preview = await ExecuteAsync(database.Services, false, default, filter, "aip");
            Assert.Equal(2, preview.PurgeCount);
            Assert.Equal(new[] { "folders/owner/items/padded", "folders/owner/items/wrong-case" },
                preview.PurgeSample.Order(StringComparer.Ordinal));
            Assert.Equal(Enumerable.Range(1, 8).Select(Id), await database.ReadUidsAsync());

            var forced = await ExecuteAsync(database.Services, true, default, filter, "aip");
            Assert.Equal(2, forced.PurgeCount);
            Assert.Equal(new[] { Id(1), Id(2), Id(5), Id(6), Id(7), Id(8) }, await database.ReadUidsAsync());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Purge_Rejects_Residual_Predicates_And_Preserves_Store_Faults(bool linq) {
        await using var database = new Database(linq);
        await database.SeedFiltersAsync();
        var original = await database.ReadUidsAsync();
        var selected = await ExecuteAsync(database.Services, false, default, "age = 20", "aip");
        Assert.Equal(1, selected.PurgeCount);
        Assert.Equal("folders/owner/items/private", Assert.Single(selected.PurgeSample));

        await Assert.ThrowsAsync<ValidationException>(() =>
            ExecuteAsync(database.Services, true, default, "age / score > 1", "cel"));
        await Assert.ThrowsAsync<ValidationException>(() =>
            ExecuteAsync(database.Services, true, default, "label : 'z'", "aip"));
        Assert.Equal(original, await database.ReadUidsAsync());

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
        }, new AdviceContext(scope.ServiceProvider), ct);
        return JsonSerializer.Deserialize<PurgeResponse>(execution.Output!, SchemataJson.Default)!;
    }

    private static Guid Id(int value) => new(value, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    private sealed class SelectionEstimator : IEfCoreCountEstimator<PurgeContext>
    {
        public Guid[]? Selected { get; private set; }

        public async ValueTask<long?> EstimateAsync<TResult>(PurgeContext context, IQueryable<TResult> query, CancellationToken ct = default) {
            var items = Assert.IsAssignableFrom<IQueryable<Item>>(query);
            Selected = (await EntityFrameworkQueryableExtensions.ToListAsync(items.Select(row => row.Uid), ct)).Order().ToArray();
            return 20;
        }
    }

    private sealed class Fault : IRepositoryRemoveAdvisor<Item>, IRepositoryBuildQueryAdvisor<Item>
    {
        private int _calls;
        public int Order => 0;
        public int Stop { get; set; }
        public bool Block { get; set; }
        public CancellationTokenSource? Cancellation { get; set; }
        public Exception? QueryFailure { get; set; }
        public string? DeniedName { get; set; }

        public Task<AdviseResult> AdviseAsync(AdviceContext context, QueryContainer<Item> query, CancellationToken ct) {
            if (QueryFailure is { } failure) return Task.FromException<AdviseResult>(failure);
            if (!query.Options.IgnoreOwner && DeniedName is { } denied) {
                query.ApplyModification(rows => rows.Where(row => row.Name != denied));
            }

            return Task.FromResult(AdviseResult.Continue);
        }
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
        public Database(bool linq, Action<IServiceCollection>? configure = null, Action<MappingSchema>? configureMapping = null) {
            var connection = $"Data Source=purge-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            _connection = new(connection);
            _connection.Open();
            var services = new ServiceCollection();
            services.AddSchemataJsonSerializer(_ => { });
            if (linq) {
                var mapping = new MappingSchema();
                mapping.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
                configureMapping?.Invoke(mapping);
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
            configure?.Invoke(services);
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

        public async Task SeedSelectionAsync() {
            using var scope = Services.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<Item>>();
            var deleted = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            foreach (var (id, name, folder, age, score, label, tombstone) in new (int, string, string, int, int?, string?, bool)[] {
                         (1, "wrong-parent", "other", 30, 1, "Ada", true),
                         (2, "denied", "owner", 20, 1, "Ada", true),
                         (3, "wrong-case", "owner", 21, null, "ada", true),
                         (4, "padded", "owner", 22, null, "Ada ", true),
                         (5, "match-a", "owner", 24, 1, "Ada", true),
                         (6, "match-b", "owner", 25, 1, "Ada", true),
                         (7, "live", "owner", 23, 1, null, false),
                         (8, "young", "owner", 10, 1, "Ada", true),
                     }) {
                await repository.AddAsync(new() {
                    Uid = Id(id), Folder = folder, Name = name, Age = age, Score = score, Label = label,
                    DeleteTime = tombstone ? deleted : null,
                }, default, new MutationOptions(IgnoreSoftDelete: true));
            }
            await repository.CommitAsync();
        }

        public async Task ChangeAgeAsync(Guid id, int age) {
            using var scope = Services.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<Item>>();
            var row = await repository.FindAsync([id], options: new(IgnoreSoftDelete: true));
            Assert.NotNull(row);
            row.Age = age;
            await repository.UpdateAsync(row);
            await repository.CommitAsync();
        }

        public async Task<Guid[]> ReadUidsAsync() {
            using var scope = Services.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<Item>>();
            return (await repository.ListAsync(rows => rows.Select(row => row.Uid), options: new(IgnoreSoftDelete: true, IgnoreOwner: true))
                                    .ToListAsync()).Order().ToArray();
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
        [global::LinqToDB.Mapping.Column(DbType = "TEXT COLLATE NOCASE")]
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

        protected override void OnModelCreating(ModelBuilder modelBuilder) {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Item>().Property(row => row.Label).UseCollation("NOCASE");
        }
    }

    private sealed class PurgeConnection(DataOptions options) : DataConnection(options);
}
