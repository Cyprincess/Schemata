using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Foundation.Managers;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Security.Foundation.Stores;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;

namespace Schemata.Authorization.Integration.Tests.Fixtures;

public sealed class Context(DbContextOptions<Context> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder model) {
        model.Entity<SchemataToken>();
        model.Entity<SchemataSecurity>();
        model.Entity<SchemataScope>();
        model.Entity<SchemataApplication>();
        model.Entity<SchemataAuthorization>();
    }
}

public sealed class Connection(DataOptions options) : DataConnection(options);

internal sealed class AuthorizationStoreHost(ServiceProvider services, string path) : IAsyncDisposable
{
    public ServiceProvider Services => services;
    public static async Task<AuthorizationStoreHost> CreateAsync(bool linq, Action<IServiceCollection>? configure = null) {
        var path = Path.Combine(Path.GetTempPath(), $"schemata-token-lifecycle-{Guid.NewGuid():N}.db");
        var services = new ServiceCollection();
        if (linq) {
            var schema = new MappingSchema();
            schema.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
            var options = new DataOptions().UseSQLite($"Data Source={path};Pooling=False").UseMappingSchema(schema);
            services.AddSingleton<Func<Connection>>(_ => () => new(options));
            using var db = new Connection(options);
            db.CreateTable<SchemataToken>();
            db.Execute("CREATE UNIQUE INDEX TokenReference ON SchemataTokens (ReferenceId)");
            db.Execute("CREATE UNIQUE INDEX TokenFamily ON SchemataTokens (FamilyKey)");
            db.Execute("CREATE UNIQUE INDEX TokenName ON SchemataTokens (Name)");
            db.Execute("CREATE UNIQUE INDEX TokenSlot ON SchemataTokens (Parent, Provider, Key)");
            db.CreateTable<SchemataSecurity>();
            db.CreateTable<SchemataScope>();
            db.CreateTable<SchemataApplication>();
            db.CreateTable<SchemataAuthorization>();
        } else {
            services.AddDbContextFactory<Context>(o => o.UseSqlite($"Data Source={path};Pooling=False")
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        }
        Register<SchemataToken>(services, linq);
        Register<SchemataSecurity>(services, linq);
        Register<SchemataScope>(services, linq);
        Register<SchemataApplication>(services, linq);
        Register<SchemataAuthorization>(services, linq);
        TestResourceTypeResolver.AddResourceTypeResolver(services,
            typeof(TestSubject), typeof(SchemataApplication), typeof(SchemataAuthorization),
            typeof(SchemataScope), typeof(SchemataToken), typeof(SchemataSecurity));
        services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IRepositoryAddAdvisor<>), typeof(ResourceNameAdvisor<>)));
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<RepositoryTokenStore<SchemataToken>>();
        services.AddScoped<ITokenStore<SchemataToken>>(sp => sp.GetRequiredService<RepositoryTokenStore<SchemataToken>>());
        services.AddScoped<SecurityStore<SchemataSecurity>>();
        services.AddScoped<IApplicationManager<SchemataApplication>, SchemataApplicationManager<SchemataApplication, SchemataAuthorization>>();
        services.AddScoped<IClientAuthentication<SchemataApplication>, NoneAuthentication<SchemataApplication>>();
        services.AddScoped<IClientAuthenticationService<SchemataApplication>, ClientAuthenticationService<SchemataApplication>>();
        services.AddScoped<ClientAssertionChannel>();
        services.AddSingleton(Options.Create(new SchemataAuthorizationOptions()));
        services.AddSingleton(Options.Create(new CodeFlowOptions()));
        services.AddSingleton(Options.Create(new JsonSerializerOptions()));
        services.AddScoped<AuthorizationCodeHandler<SchemataApplication, SchemataToken>>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ICodeExchangeAdvisor<SchemataApplication>, AdviceCodeExchangeValidation<SchemataApplication, SchemataToken>>());
        configure?.Invoke(services);
        var root = services.BuildServiceProvider();
        if (!linq) {
            await using var db = await root.GetRequiredService<IDbContextFactory<Context>>().CreateDbContextAsync();
            await db.Database.EnsureCreatedAsync();
        }
        return new(root, path);
    }
    private static void Register<T>(IServiceCollection services, bool linq) where T : class {
        if (linq) services.AddRepository<T, LinqToDbRepository<Connection, T>>();
        else services.AddRepository<T, EfCoreRepository<Context, T>>();
    }
    public async ValueTask DisposeAsync() {
        await services.DisposeAsync();
        File.Delete(path);
    }
}
