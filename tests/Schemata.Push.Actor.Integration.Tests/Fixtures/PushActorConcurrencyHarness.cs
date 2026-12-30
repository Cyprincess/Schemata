using System;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Core;
using Schemata.Actor.Skeleton;
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Control;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;

namespace Schemata.Push.Actor.Integration.Tests.Fixtures;

public sealed class PushActorConcurrencyHarness : IAsyncDisposable
{
    public required SqliteConnection Connection { get; init; }
    public required ServiceProvider  Root       { get; init; }

    public static async Task<PushActorConcurrencyHarness> BuildAsync<TSubscription>()
        where TSubscription : SchemataPushSubscription, new() {
        var connectionString = $"Data Source=file:{Guid.NewGuid():n}?mode=memory&cache=shared";
        var connection       = new SqliteConnection(connectionString);
        connection.Open();

        var services = new ServiceCollection();
        services.AddDbContextFactory<TestDbContext<TSubscription>>(options => options
                     .UseSqlite(connectionString)
                     .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<TSubscription, EfCoreRepository<TestDbContext<TSubscription>, TSubscription>>();
        services.AddScoped<IUnitOfWork<TestDbContext<TSubscription>>, EfCoreUnitOfWork<TestDbContext<TSubscription>>>();
        var registry = new ResourceRegistry();
        registry.Add(new(typeof(TSubscription)), []);
        registry.Add(new(typeof(TestOwner)), []);
        services.TryAddSingleton(registry);
        services.TryAddSingleton<IResourceTypeResolver, DefaultResourceTypeResolver>();
        services.TryAddEnumerable(
            ServiceDescriptor.Scoped<IRepositoryAddAdvisor<TSubscription>, PushSubscriptionNameAdvisor<TSubscription>>());

        services.AddLogging();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddAuthorization(options => {
            options.AddPolicy(PushPolicies.Create, policy => policy.RequireAuthenticatedUser().RequireClaim("permission", PushPolicies.Create));
            options.AddPolicy(PushPolicies.List, policy => policy.RequireAuthenticatedUser().RequireClaim("permission", PushPolicies.List));
            options.AddPolicy(PushPolicies.Delete, policy => policy.RequireAuthenticatedUser().RequireClaim("permission", PushPolicies.Delete));
        });
        services.AddKeyedScoped<IPushSubscriptionControlPolicy, AllowEmailSubscriptionPolicy>("email");
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseActor();
        builder.UsePush<TSubscription>().UseActor();
        builder.Invoke(services);

        var root = services.BuildServiceProvider();

        await using (var scope = root.CreateAsyncScope()) {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext<TSubscription>>();
            await db.Database.EnsureCreatedAsync();
        }

        return new() { Connection = connection, Root = root };
    }

    public async ValueTask DisposeAsync() {
        Exception? failure = null;
        try {
            if (Root.GetService<IActorSystem>() is IActorSystemLifetime lifetime) {
                await lifetime.ShutdownAsync(default);
            }
        } catch (Exception error) { failure = error; }
        try { await Root.DisposeAsync(); }
        catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
        try { await Connection.DisposeAsync(); }
        catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class AllowEmailSubscriptionPolicy : IPushSubscriptionControlPolicy
    {
        public ValueTask AuthorizeCreateAsync(
            ClaimsPrincipal?                      principal,
            string                                owner,
            string                                providerKey,
            IReadOnlyDictionary<string, string?>? metadata,
            CancellationToken                     ct = default
        ) => ValueTask.CompletedTask;
    }
}