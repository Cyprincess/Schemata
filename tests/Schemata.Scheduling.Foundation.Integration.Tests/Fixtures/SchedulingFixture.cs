using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;

public sealed class SchedulingFixture(bool supplyNames = true, string? path = null,
    IRepositoryUpdateAdvisor<SchemataJobExecution>? executionUpdate = null,
    Action<IServiceCollection>? configure = null,
    IInterceptor? interceptor = null) : IAsyncLifetime
{
    private readonly string _dbPath = path ?? $"{Guid.NewGuid():n}.db";
    private ServiceProvider?   _root;

    public MutableClock Clock { get; } = new(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    public BlockingJob BlockingJob { get; } = new();

    public BlockingJobUpdateAdvisor BlockingJobUpdateAdvisor { get; } = new();

    public IServiceProvider Services => _root!;

    public async Task InitializeAsync() {
        var registry = new DefaultScheduledJobRegistry();
        registry.Register<BlockingJob>(BlockingJob.Key);

        var services = new ServiceCollection();

        services.AddDbContextFactory<SchedulingDbContext>(opts => {
            opts.UseSqlite($"Data Source={_dbPath};Pooling=False")
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>();
            if (interceptor is not null) opts.AddInterceptors(interceptor);
        });

        services.AddRepository<SchemataJob, EfCoreRepository<SchedulingDbContext, SchemataJob>>();
        services.AddRepository<SchemataJobExecution, EfCoreRepository<SchedulingDbContext, SchemataJobExecution>>();
        SchedulingTestResources.AddResourceTypeResolver(services, typeof(SchemataJob), typeof(SchemataJobExecution));
        if (supplyNames) {
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJob>, AdviceAddResourceName<SchemataJob>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJobExecution>, AdviceAddResourceName<SchemataJobExecution>>());
        }

        services.AddScoped<IUnitOfWork<SchedulingDbContext>, EfCoreUnitOfWork<SchedulingDbContext>>();

        services.AddSingleton<TimeProvider>(Clock);
        services.AddSingleton<IScheduledJobRegistry>(registry);
        services.AddSingleton(BlockingJob);
        services.AddSingleton<IRepositoryUpdateAdvisor<SchemataJob>>(BlockingJobUpdateAdvisor);
        if (executionUpdate is not null) services.AddSingleton(executionUpdate);
        services.AddSchemataScheduling();
        services.AddSchemataSchedulingRepositoryStore();
        configure?.Invoke(services);

        _root = services.BuildServiceProvider();

        await using (var scope = _root.CreateAsyncScope()) {
            var db = scope.ServiceProvider.GetRequiredService<SchedulingDbContext>();
            await db.Database.EnsureCreatedAsync();
        }

        await _root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>().StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync() {
        if (_root is not null) {
            await _root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>().StopAsync(CancellationToken.None);
            await _root.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) {
            File.Delete(_dbPath);
        }
    }

    public (IRepository<TEntity> Repository, IServiceScope Scope) CreateScope<TEntity>()
        where TEntity : class {
        var scope      = _root!.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<TEntity>>();
        return (repository, scope);
    }

    public async Task<SchemataJob?> JobAsync(string name) {
        var (repository, scope) = CreateScope<SchemataJob>();
        using (scope) {
            return await repository.FirstOrDefaultAsync<SchemataJob>(
                q => q.Where(job => job.Name == name), CancellationToken.None);
        }
    }
}
