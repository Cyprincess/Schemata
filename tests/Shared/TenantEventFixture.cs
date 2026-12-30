using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Core;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.Skeleton;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Foundation.Features;
using Schemata.Tenancy.Foundation.Integration.Tests.Fixtures;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;

namespace Schemata.TestFixtures;

internal static class TenantEventFixture
{
    public static async Task<(ServiceProvider Root, Guid TenantUid, EventObservations Observations)> CreateAsync(
        SqliteConnection connection, bool fail) {
        var observations = new EventObservations(fail);
        var services = new ServiceCollection();
        services.AddSingleton(observations);
        services.AddDbContextFactory<TenantCatalogDatabase>(options => options.UseSqlite(connection).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantCatalogDatabase, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantCatalogDatabase, SchemataTenantHost>>();
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseEvent().RegisterEvent<Notice>("notice").UseProducer(producer => producer.UseInProcess());
        builder.Invoke(services);
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        services.Configure<SchemataTenancyOptions>(options => options.DynamicOverrides.Add((_, tenant, _) => {
            tenant.AddScoped<IEventBus, EventBus>();
            tenant.AddScoped<IEventHandler<Notice>, Subscriber>();
        }));
        new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch();
        var root = services.BuildServiceProvider();
        try {
            var tenant = new SchemataTenant { Name = "event" };
            await using var setup = root.CreateAsyncScope();
            await setup.ServiceProvider.GetRequiredService<TenantCatalogDatabase>().Database.EnsureCreatedAsync();
            await setup.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>().CreateAsync(tenant, default);
            return (root, tenant.Uid, observations);
        } catch {
            await root.DisposeAsync();
            throw;
        }
    }

    public sealed record Notice : IEvent;

    public sealed class Subscriber(SchemataTenant tenant, TenantIdentity identity, EventObservations observations) : IEventHandler<Notice>, IAsyncDisposable
    {
        public async Task HandleAsync(Notice notice, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct) {
            await Task.Yield();
            observations.Handled.Add((tenant.Uid, identity.Uid));
            if (observations.Fail) throw observations.HandlerFailure;
        }

        public async ValueTask DisposeAsync() {
            await Task.Yield();
            observations.Disposed.Add((tenant.Uid, identity.Uid));
            if (observations.Fail) throw observations.CleanupFailure;
        }
    }

    public sealed class EventObservations(bool fail)
    {
        public List<(Guid Tenant, Guid? Identity)> Handled { get; } = [];
        public List<(Guid Tenant, Guid? Identity)> Disposed { get; } = [];
        public bool Fail { get; } = fail;
        public Exception HandlerFailure { get; } = new InvalidOperationException("event handler");
        public Exception CleanupFailure { get; } = new ApplicationException("event cleanup");
    }
}
