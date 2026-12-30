using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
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
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;

namespace Schemata.Push.Tests.Fixtures;

internal sealed class ManagedPushHost(WebApplication app, SqliteConnection connection) : IAsyncDisposable
{
    public IServiceProvider Services => app.Services;

    public static async Task<ManagedPushHost> StartAsync(Action<SchemataBuilder> configure, Action<IServiceCollection>? services = null,
                                                        bool independentConnections = false) {
        var connection = new SqliteConnection(independentConnections
            ? $"Data Source=push-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False;Default Timeout=3" : "Data Source=:memory:");
        try {
            await connection.OpenAsync();
            var builder = WebApplication.CreateBuilder();
            builder.UseSchemata(configure);
            AddRepository(builder.Services, connection, independentConnections);
            builder.Services.AddSingleton<IDataProtectionProvider, EphemeralDataProtectionProvider>();
            services?.Invoke(builder.Services);
            var app = builder.Build();
            try {
                await CreateDatabaseAsync(app.Services);
                return new(app, connection);
            } catch {
                await app.DisposeAsync();
                throw;
            }
        } catch {
            await connection.DisposeAsync();
            throw;
        }
    }

    public static void AddRepository(IServiceCollection services, SqliteConnection connection, bool independentConnections = false) {
        services.AddDbContextFactory<Subscriptions>(options => {
            if (independentConnections) options.UseSqlite(connection.ConnectionString);
            else options.UseSqlite(connection);
            options.ReplaceService<IModelCustomizer, SchemataModelCustomizer>();
        });
        services.AddRepository<SchemataPushSubscription, EfCoreRepository<Subscriptions, SchemataPushSubscription>>();
        services.AddScoped<IUnitOfWork<Subscriptions>, EfCoreUnitOfWork<Subscriptions>>();
        services.AddSingleton<IRepositoryAddAdvisor<SchemataPushSubscription>, SubscriptionNames>();
        var resources = new ResourceRegistry();
        resources.Add(new(typeof(UserReference)), []);
        resources.Add(new(typeof(SchemataPushSubscription)), []);
        services.AddSingleton(resources);
        services.AddSingleton<IResourceTypeResolver, DefaultResourceTypeResolver>();
    }

    public static async Task CreateDatabaseAsync(IServiceProvider services) {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Subscriptions>().Database.EnsureCreatedAsync();
    }

    public Task<PushEndpoint> EnrollAsync(string provider, string key, string address,
        Dictionary<string, string?>? metadata = null, Dictionary<string, string?>? credentials = null, CancellationToken ct = default,
        string owner = "users/alice", string[]? channels = null, string[]? topics = null) =>
        EnrollAsync(Services, provider, key, address, metadata, credentials, ct, owner, channels, topics);

    public static async Task<PushEndpoint> EnrollAsync(IServiceProvider services, string provider, string key, string address,
        Dictionary<string, string?>? metadata = null, Dictionary<string, string?>? credentials = null, CancellationToken ct = default,
        string owner = "users/alice", string[]? channels = null, string[]? topics = null) {
        await using var scope = services.CreateAsyncScope();
        var executor = scope.ServiceProvider.GetRequiredService<IRequestExecutor>();
        var row = await executor.StartAsync<AddPushSubscriptionRequest, SchemataPushSubscription?>(
            new(owner, provider, key, metadata, new(new(address, credentials), channels, topics)), scope.ServiceProvider, ct);
        if (row?.CanonicalName is not { } name) throw new InvalidOperationException("Managed enrollment did not return a reference.");
        return new(provider, name, row.BindingVersion);
    }

    public static IHttpClientFactory HttpFactory(HttpMessageHandler handler) => new FixedHttpClientFactory(handler);

    public static IHttpClientFactory HttpFactory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new FixedHttpClientFactory(new CallbackHandler(send));

    private sealed class FixedHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private sealed class CallbackHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    public async ValueTask DisposeAsync() {
        try {
            await app.DisposeAsync();
        } finally {
            await connection.DisposeAsync();
        }
    }

    public sealed class Subscriptions(DbContextOptions<Subscriptions> options) : DbContext(options)
    {
        public DbSet<SchemataPushSubscription> PushSubscriptions => Set<SchemataPushSubscription>();
    }

    [CanonicalName("users/{user}")]
    private sealed class UserReference : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
    }

    private sealed class SubscriptionNames : IRepositoryAddAdvisor<SchemataPushSubscription>
    {
        public int Order => int.MinValue;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, IRepository<SchemataPushSubscription> repository,
            SchemataPushSubscription entity, MutationOptions options, CancellationToken ct = default) {
            entity.Name ??= Guid.NewGuid().ToString("N");
            return Task.FromResult(AdviseResult.Continue);
        }
    }
}
