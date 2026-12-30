using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Core;
using Schemata.Dispatch;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Skeleton.Entities;

namespace Schemata.Push.Foundation.Integration.Tests.Fixtures;

public sealed class EfCorePushSubscriptionFixture(
    bool nameAdvisor = true,
    bool blockCreate = false,
    bool blockUndelete = false,
    bool blockRemove = false) : IPushSubscriptionFixture
{
    private int _names;

    private readonly BlockPushSubscriptionUndelete _undeleteBlocker = new();
    private readonly BlockPushSubscriptionRemove   _removeBlocker   = new();

    private readonly string _dbPath = $"{Guid.NewGuid():n}.db";

    private ServiceProvider? _root;

    public async Task InitializeAsync() {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddDbContextFactory<PushDbContext>(options => options.UseSqlite($"Data Source={_dbPath};Pooling=False")
                                                              .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());

        services.AddRepository<SchemataPushSubscription, EfCoreRepository<PushDbContext, SchemataPushSubscription>>();
        services.AddScoped<IUnitOfWork<PushDbContext>, EfCoreUnitOfWork<PushDbContext>>();
        services.AddSingleton(TimeProvider.System);
        PushTestResources.AddResourceTypeResolver(services, typeof(SchemataPushSubscription));
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UsePush();
        builder.Invoke(services);

        if (nameAdvisor) {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IRepositoryAddAdvisor<SchemataPushSubscription>>(
                new AdviceAddSubscriptionName(() => $"subscription-{++_names}")));
        }
        if (blockCreate) {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IRepositoryAddAdvisor<SchemataPushSubscription>>(
                new BlockPushSubscriptionCreate()));
        }
        if (blockUndelete) {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IRepositoryUpdateAdvisor<SchemataPushSubscription>>(
                _undeleteBlocker));
        }
        if (blockRemove) {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IRepositoryRemoveAdvisor<SchemataPushSubscription>>(
                _removeBlocker));
        }

        _root = services.BuildServiceProvider();

        await using var scope = _root.CreateAsyncScope();
        var           db    = scope.ServiceProvider.GetRequiredService<PushDbContext>();
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync() {
        if (_root is not null) {
            await _root.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) {
            File.Delete(_dbPath);
        }
    }

    public async Task<SchemataPushSubscription?> AddAsync(AddPushSubscriptionRequest request) {
        await using var scope   = _root!.CreateAsyncScope();
        var             handler = scope.ServiceProvider.GetRequiredService<IRequestHandler<AddPushSubscriptionRequest, SchemataPushSubscription?>>();
        return await handler.HandleAsync(request, new AdviceContext(scope.ServiceProvider), CancellationToken.None);
    }

    public async Task<SchemataPushSubscription?> AddDirectAsync(SchemataPushSubscription entity) {
        await using var scope    = _root!.CreateAsyncScope();
        var             mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<SchemataPushSubscription>>();
        var             outcome  = await mutation.CreateAsync(entity, null, CancellationToken.None);
        return outcome == MutationResult.Applied ? entity : null;
    }

    public async Task<MutationResult> UpdateAsync(Guid uid, Action<SchemataPushSubscription> mutate) {
        await using var scope      = _root!.CreateAsyncScope();
        var             repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataPushSubscription>>();
        var             existing   = await repository.SingleOrDefaultAsync(
            q => q.Where(x => x.Uid == uid),
            CancellationToken.None,
            new QueryOptions(IgnoreSoftDelete: true, IgnoreCache: true));
        if (existing is null) {
            return MutationResult.NoWrite;
        }

        mutate(existing);
        var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<SchemataPushSubscription>>();
        return await mutation.UpdateAsync(existing, null, ct: CancellationToken.None);
    }

    public async Task<MutationResult> UpdateDetachedAsync(SchemataPushSubscription entity) {
        await using var scope    = _root!.CreateAsyncScope();
        var             mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<SchemataPushSubscription>>();
        return await mutation.UpdateAsync(entity, null, ct: CancellationToken.None);
    }

    public async Task RemoveAsync(RemovePushSubscriptionRequest request) {
        await using var scope   = _root!.CreateAsyncScope();
        var             handler = scope.ServiceProvider.GetRequiredService<IRequestHandler<RemovePushSubscriptionRequest, Unit>>();
        await handler.HandleAsync(request, new AdviceContext(scope.ServiceProvider), CancellationToken.None);
    }

    public void BlockUndelete() {
        _undeleteBlocker.Enabled = true;
    }

    public void BlockRemove() {
        _removeBlocker.Enabled = true;
    }

    public async Task<List<SchemataPushSubscription>> SubscriptionsAsync() {
        await using var scope      = _root!.CreateAsyncScope();
        var             repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataPushSubscription>>();
        var             rows       = new List<SchemataPushSubscription>();
        await foreach (var row in repository.ListAsync(query => query.OrderBy(row => row.Owner)
                                                                     .ThenBy(row => row.Provider)
                                                                     .ThenBy(row => row.ProviderKey),
                                                       CancellationToken.None,
                                                       new QueryOptions(IgnoreSoftDelete: true))) {
            rows.Add(row);
        }

        return rows;
    }
}
