using System;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Mapster;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Dispatch;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Mapping.Skeleton;
using Schemata.Resource.Foundation;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Resource.Skeleton.Commands;

namespace Schemata.Resource.Foundation.Integration.Tests.Fixtures;

internal sealed class FreshnessDatabase : IAsyncDisposable
{
    internal const string Name = "widgets/original";

    private readonly SqliteConnection _connection;
    public ServiceProvider Services { get; }
    public ManualClock Clock { get; } = new();
    public CommitObserver Commits { get; } = new();

    public FreshnessDatabase(bool linq, Action<IServiceCollection>? configure = null, bool omitProjectedStamp = false,
        Action<IServiceCollection>? beforeResourceRegistration = null) {
        var connection = $"Data Source=resource-freshness-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _connection = new(connection);
        _connection.Open();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSchemataJsonSerializer(_ => { });
        services.AddSingleton<TimeProvider>(Clock);
        services.AddSingleton<IRepositoryCommittedAdvisor<FreshnessWidget>>(Commits);
        services.AddScoped<IResourceCreateAdvisor<FreshnessWidget, FreshnessRequest, FreshnessDetail>, AssignAddressedName>();
        services.AddScoped<IRepositoryAddAdvisor<FreshnessWidget>, AssignConsumerName>();
        var maps = new TypeAdapterConfig();
        if (omitProjectedStamp) {
            maps.NewConfig<FreshnessWidget, FreshnessDetail>().Ignore(detail => detail.Timestamp);
        }
        services.AddSingleton<ISimpleMapper>(new Schemata.Mapping.Mapster.SimpleMapper(maps));

        if (linq) {
            var mapping = new MappingSchema();
            mapping.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
            var options = new DataOptions().UseSQLite(connection).UseMappingSchema(mapping);
            services.AddSingleton<Func<WidgetConnection>>(_ => () => new(options));
            services.AddRepository<FreshnessWidget, LinqToDbRepository<WidgetConnection, FreshnessWidget>>();
            using var db = new WidgetConnection(options);
            db.CreateTable<FreshnessWidget>();
        } else {
            services.AddDbContextFactory<WidgetContext>(options => options.UseSqlite(connection)
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            services.AddRepository<FreshnessWidget, EfCoreRepository<WidgetContext, FreshnessWidget>>();
        }

        beforeResourceRegistration?.Invoke(services);
        var resourceOptions = new SchemataOptions();
        ResourceRegistry.GetOrAdd(resourceOptions, services).Add(
            new ResourceAttribute<FreshnessWidget, FreshnessRequest, FreshnessDetail, FreshnessDetail>(), []);
        services.AddSchemataResources(resourceOptions);
        configure?.Invoke(services);
        Services = services.BuildServiceProvider();
        if (!linq) {
            using var db = Services.GetRequiredService<IDbContextFactory<WidgetContext>>().CreateDbContext();
            db.Database.EnsureCreated();
        }
    }

    public async Task SeedAsync() {
        await using var scope = Services.CreateAsyncScope();
        await using var repository = scope.ServiceProvider.GetRequiredService<IRepository<FreshnessWidget>>();
        await repository.AddAsync(new() { Name = "original", Label = "initial", Note = "retained" });
        await repository.CommitAsync();
        Commits.Count = 0;
    }

    public async Task<FreshnessWidget?> ReadAsync(string name = Name) {
        await using var scope = Services.CreateAsyncScope();
        await using var repository = scope.ServiceProvider.GetRequiredService<IRepository<FreshnessWidget>>();
        return await repository.SingleOrDefaultAsync(query => query.Where(widget => widget.CanonicalName == name));
    }

    public async Task<FreshnessDetail?> GetAsync(bool direct = false) {
        await using var scope = Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (direct) {
            return (await services.GetRequiredService<ResourceOperationHandler<FreshnessWidget, FreshnessRequest, FreshnessDetail, FreshnessDetail>>()
                .GetAsync(Name, null, new(services), default)).Detail;
        }
        return (await services.GetRequiredService<IRequestDispatcher>()
            .SendAsync<GetResourceQueryRequest<FreshnessWidget, FreshnessDetail>, GetResultBase<FreshnessDetail>>(
                new(new() { CanonicalName = Name }, null))).Detail;
    }

    public async Task<FreshnessDetail?> CreateAsync(FreshnessRequest request, ClaimsPrincipal? principal = null) {
        await using var scope = Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
            .SendAsync<CreateResourceRequest<FreshnessWidget, FreshnessRequest, FreshnessDetail>, CreateResultBase<FreshnessDetail>>(
                new(request, principal))).Detail;
    }

    public async Task<FreshnessDetail?> UpdateAsync(FreshnessRequest request, string name = Name, ClaimsPrincipal? principal = null) {
        await using var scope = Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
            .SendAsync<UpdateResourceRequest<FreshnessWidget, FreshnessRequest, FreshnessDetail>, UpdateResultBase<FreshnessDetail>>(
                new(name, request, principal))).Detail;
    }

    public async ValueTask DisposeAsync() {
        await Services.DisposeAsync();
        await _connection.DisposeAsync();
    }

    internal sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal sealed class CommitObserver : IRepositoryCommittedAdvisor<FreshnessWidget>
    {
        public int Order => 0;
        public int Count { get; set; }
        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, IRepository<FreshnessWidget> repository,
            MutationOptions options, CancellationToken ct = default) {
            Count++;
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class AssignAddressedName : IResourceCreateAdvisor<FreshnessWidget, FreshnessRequest, FreshnessDetail>
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, FreshnessRequest request, FreshnessWidget entity,
            ClaimsPrincipal? caller, HandledResponse<CreateResultBase<FreshnessDetail>> handled, CancellationToken ct = default) {
            if (request.CanonicalName is { } address) {
                entity.Name = address[(address.LastIndexOf('/') + 1)..];
            }
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class AssignConsumerName : IRepositoryAddAdvisor<FreshnessWidget>
    {
        public int Order => AdviceAddCanonicalName.DefaultOrder - 1;
        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, IRepository<FreshnessWidget> repository,
            FreshnessWidget entity, MutationOptions options, CancellationToken ct = default) {
            entity.Name ??= entity.Label;
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class WidgetContext(DbContextOptions<WidgetContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<FreshnessWidget>();
    }

    private sealed class WidgetConnection(DataOptions options) : DataConnection(options);
}

[CanonicalName("widgets/{widget}")]
[System.ComponentModel.DataAnnotations.Schema.Table("FreshnessWidgets")]
[Schemata.Abstractions.Entities.PrimaryKey(nameof(Uid))]
public sealed class FreshnessWidget : ICanonicalName, IIdentifier, IConcurrency, ITimestamp
{
    public Guid Uid { get; set; }
    [ConcurrencyCheck]
    public Guid Timestamp { get; set; }
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
    public string? Label { get; set; }
    public string? Note { get; set; }
    public DateTime? CreateTime { get; set; }
    public DateTime? UpdateTime { get; set; }
}

public sealed class FreshnessRequest : ICanonicalName, IUpdateMask, IAllowMissing, IFreshness, IValidation, IRequestIdentification
{
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
    public string? Label { get; set; }
    public string? Note { get; set; }
    public string? UpdateMask { get; set; }
    public bool AllowMissing { get; set; }
    public bool ValidateOnly { get; set; }
    public string? RequestId { get; set; }
    public string? EntityTag { get; set; }
}

public sealed class FreshnessDetail : ICanonicalName, IConcurrency, ITimestamp, IFreshness
{
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
    public string? Label { get; set; }
    public string? Note { get; set; }
    public Guid Timestamp { get; set; }
    public DateTime? CreateTime { get; set; }
    public DateTime? UpdateTime { get; set; }
    public string? EntityTag { get; set; }
}
