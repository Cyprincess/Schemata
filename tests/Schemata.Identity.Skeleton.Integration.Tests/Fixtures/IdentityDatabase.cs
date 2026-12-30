using System;
using System.Linq;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.Data.Sqlite;
using Moq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Mutations;
using Schemata.Identity.Skeleton.Stores;
using System.Threading;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Identity.Skeleton.Services;
using IdentityRoleStore = Schemata.Identity.Skeleton.Stores.SchemataRoleStore<Schemata.Identity.Skeleton.Entities.SchemataRole, Schemata.Identity.Skeleton.Entities.SchemataRoleClaim, Schemata.Identity.Skeleton.Entities.SchemataUserRole>;
using IdentityUserStore = Schemata.Identity.Skeleton.Stores.SchemataUserStore<Schemata.Identity.Skeleton.Entities.SchemataUser, Schemata.Identity.Skeleton.Entities.SchemataRole, Schemata.Identity.Skeleton.Entities.SchemataUserClaim, Schemata.Identity.Skeleton.Entities.SchemataUserRole, Schemata.Identity.Skeleton.Entities.SchemataUserLogin, Schemata.Identity.Skeleton.Entities.SchemataUserToken, Schemata.Identity.Skeleton.Entities.SchemataRoleClaim>;

namespace Schemata.Identity.Skeleton.Integration.Tests.Fixtures;

internal sealed class IdentityDatabase : IAsyncDisposable
{
    private sealed class BlockPrimary : IRepositoryRemoveAdvisor<SchemataUser>, IRepositoryRemoveAdvisor<SchemataRole>
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataUser> repository, SchemataUser row, MutationOptions options, CancellationToken ct) {
            return Task.FromResult(AdviseResult.Block);
        }
        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataRole> repository, SchemataRole row, MutationOptions options, CancellationToken ct) {
            return Task.FromResult(AdviseResult.Block);
        }
    }

    private sealed class BlockClaim : IRepositoryRemoveAdvisor<SchemataUserClaim>, IRepositoryRemoveAdvisor<SchemataRoleClaim>
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataUserClaim> repository, SchemataUserClaim row, MutationOptions options, CancellationToken ct) {
            return Task.FromResult(AdviseResult.Block);
        }
        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataRoleClaim> repository, SchemataRoleClaim row, MutationOptions options, CancellationToken ct) {
            return Task.FromResult(AdviseResult.Block);
        }
    }

    private readonly SqliteConnection _connection;
    public ServiceProvider Services { get; }

    public IdentityDatabase(bool linq, bool blockPrimary = false, bool blockClaim = false,
        Action<IServiceCollection>? configure = null, IInterceptor? interceptor = null) {
        var connection = $"Data Source=deletion-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _connection = new(connection);
        _connection.Open();
        var services = new ServiceCollection();
        if (linq) {
            var mapping = new MappingSchema();
            mapping.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
            var options = new DataOptions().UseSQLite(connection).UseMappingSchema(mapping);
            services.AddSingleton<Func<DeletionConnection>>(_ => () => new(options));
            services.AddRepository<SchemataUser, LinqToDbRepository<DeletionConnection, SchemataUser>>();
            services.AddRepository<SchemataRole, LinqToDbRepository<DeletionConnection, SchemataRole>>();
            services.AddRepository<SchemataUserClaim, LinqToDbRepository<DeletionConnection, SchemataUserClaim>>();
            services.AddRepository<SchemataRoleClaim, LinqToDbRepository<DeletionConnection, SchemataRoleClaim>>();
            services.AddRepository<SchemataUserRole, LinqToDbRepository<DeletionConnection, SchemataUserRole>>();
            services.AddRepository<SchemataUserLogin, LinqToDbRepository<DeletionConnection, SchemataUserLogin>>();
            services.AddRepository<SchemataUserToken, LinqToDbRepository<DeletionConnection, SchemataUserToken>>();
            using var db = new DeletionConnection(options);
            db.CreateTable<SchemataUser>();
            db.CreateTable<SchemataRole>();
            db.CreateTable<SchemataUserClaim>();
            db.CreateTable<SchemataRoleClaim>();
            db.CreateTable<SchemataUserRole>();
            db.CreateTable<SchemataUserLogin>();
            db.CreateTable<SchemataUserToken>();
        } else {
            services.AddDbContextFactory<IdentityDbContext>(options => {
                options.UseSqlite(connection).ReplaceService<IModelCustomizer, SchemataModelCustomizer>();
                if (interceptor is not null) options.AddInterceptors(interceptor);
            });
            services.AddRepository<SchemataUser, EfCoreRepository<IdentityDbContext, SchemataUser>>();
            services.AddRepository<SchemataRole, EfCoreRepository<IdentityDbContext, SchemataRole>>();
            services.AddRepository<SchemataUserClaim, EfCoreRepository<IdentityDbContext, SchemataUserClaim>>();
            services.AddRepository<SchemataRoleClaim, EfCoreRepository<IdentityDbContext, SchemataRoleClaim>>();
            services.AddRepository<SchemataUserRole, EfCoreRepository<IdentityDbContext, SchemataUserRole>>();
            services.AddRepository<SchemataUserLogin, EfCoreRepository<IdentityDbContext, SchemataUserLogin>>();
            services.AddRepository<SchemataUserToken, EfCoreRepository<IdentityDbContext, SchemataUserToken>>();
        }
        services.TryAddScoped<IResourceMutation<SchemataUser>, UserResourceMutation<SchemataUser, SchemataUserClaim, SchemataUserRole, SchemataUserLogin, SchemataUserToken>>();
        services.TryAddScoped<IResourceMutation<SchemataRole>, RoleResourceMutation<SchemataRole, SchemataRoleClaim, SchemataUserRole>>();
        if (blockPrimary) {
            services.AddSingleton<IRepositoryRemoveAdvisor<SchemataUser>, BlockPrimary>();
            services.AddSingleton<IRepositoryRemoveAdvisor<SchemataRole>, BlockPrimary>();
        }
        if (blockClaim) {
            services.AddSingleton<IRepositoryRemoveAdvisor<SchemataUserClaim>, BlockClaim>();
            services.AddSingleton<IRepositoryRemoveAdvisor<SchemataRoleClaim>, BlockClaim>();
        }
        services.AddScoped<SchemataUserStore<SchemataUser, SchemataRole, SchemataUserClaim, SchemataUserRole, SchemataUserLogin, SchemataUserToken, SchemataRoleClaim>>();
        services.AddScoped<SchemataRoleStore<SchemataRole, SchemataRoleClaim, SchemataUserRole>>();
        services.AddSingleton<ILookupNormalizer, UpperInvariantLookupNormalizer>();
        services.AddSingleton(Mock.Of<IEmailNormalizer>());
        services.AddSingleton(Mock.Of<IPhoneNumberNormalizer>());
        services.AddScoped<IUserStore<SchemataUser>>(sp => sp.GetRequiredService<IdentityUserStore>());
        services.AddScoped<IRoleStore<SchemataRole>>(sp => sp.GetRequiredService<IdentityRoleStore>());
        services.AddIdentityCore<SchemataUser>().AddUserManager<SchemataUserManager<SchemataUser>>()
                .AddRoles<SchemataRole>().AddRoleManager<SchemataRoleManager<SchemataRole>>();
        services.RemoveAll<IUserValidator<SchemataUser>>();
        services.RemoveAll<IRoleValidator<SchemataRole>>();
        configure?.Invoke(services);
        Services = services.BuildServiceProvider();
        if (!linq) {
            using var db = Services.GetRequiredService<IDbContextFactory<IdentityDbContext>>().CreateDbContext();
            db.Database.EnsureCreated();
        }
    }

    public async Task SeedAsync() {
        using var scope = Services.CreateScope();
        var provider = scope.ServiceProvider;
        var users = provider.GetRequiredService<IRepository<SchemataUser>>();
        await users.AddRangeAsync([
            new() { Name = "owner", CanonicalName = "users/owner", UserName = "owner" },
            new() { Name = "other", CanonicalName = "users/other", UserName = "other" },
        ]);
        await users.CommitAsync();
        var roles = provider.GetRequiredService<IRepository<SchemataRole>>();
        await roles.AddRangeAsync([
            new() { Name = "owner", CanonicalName = "roles/owner", DisplayName = "owner", NormalizedName = "OWNER" },
            new() { Name = "other", CanonicalName = "roles/other", DisplayName = "other", NormalizedName = "OTHER" },
        ]);
        await roles.CommitAsync();
        var links = provider.GetRequiredService<IRepository<SchemataUserRole>>();
        await links.AddRangeAsync([
            new() { UserId = "users/owner", RoleId = "roles/owner" },
            new() { UserId = "users/other", RoleId = "roles/other" },
        ]);
        await links.CommitAsync();
        var userClaims = provider.GetRequiredService<IRepository<SchemataUserClaim>>();
        await userClaims.AddRangeAsync([
            new() { Uid = Guid.NewGuid(), UserId = "users/owner", ClaimType = "permission", ClaimValue = "owner" },
            new() { Uid = Guid.NewGuid(), UserId = "users/other", ClaimType = "permission", ClaimValue = "other" },
        ]);
        await userClaims.CommitAsync();
        var roleClaims = provider.GetRequiredService<IRepository<SchemataRoleClaim>>();
        await roleClaims.AddRangeAsync([
            new() { Uid = Guid.NewGuid(), RoleId = "roles/owner", ClaimType = "permission", ClaimValue = "owner" },
            new() { Uid = Guid.NewGuid(), RoleId = "roles/other", ClaimType = "permission", ClaimValue = "other" },
        ]);
        await roleClaims.CommitAsync();
        var logins = provider.GetRequiredService<IRepository<SchemataUserLogin>>();
        await logins.AddRangeAsync([
            new() { LoginProvider = "owner", ProviderKey = "owner", UserId = "users/owner" },
            new() { LoginProvider = "other", ProviderKey = "other", UserId = "users/other" },
        ]);
        await logins.CommitAsync();
        var tokens = provider.GetRequiredService<IRepository<SchemataUserToken>>();
        await tokens.AddRangeAsync([
            new() { UserId = "users/owner", LoginProvider = "owner", Name = "owner" },
            new() { UserId = "users/other", LoginProvider = "other", Name = "other" },
        ]);
        await tokens.CommitAsync();
    }

    public async Task<TEntity> ReadAsync<TEntity>(string name) where TEntity : class, ICanonicalName {
        await using var scope = Services.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<TEntity>>();
        return await repository.SingleOrDefaultAsync(query => query.Where(row => row.CanonicalName == name))
            ?? throw new InvalidOperationException($"Fixture record '{name}' is missing.");
    }

    public async Task<int[]> CountsAsync() {
        using var scope = Services.CreateScope();
        var provider = scope.ServiceProvider;
        return [
            await provider.GetRequiredService<IRepository<SchemataUser>>().CountAsync(q => q),
            await provider.GetRequiredService<IRepository<SchemataRole>>().CountAsync(q => q),
            await provider.GetRequiredService<IRepository<SchemataUserRole>>().CountAsync(q => q),
            await provider.GetRequiredService<IRepository<SchemataUserClaim>>().CountAsync(q => q),
            await provider.GetRequiredService<IRepository<SchemataRoleClaim>>().CountAsync(q => q),
            await provider.GetRequiredService<IRepository<SchemataUserLogin>>().CountAsync(q => q),
            await provider.GetRequiredService<IRepository<SchemataUserToken>>().CountAsync(q => q),
        ];
    }

    public async ValueTask DisposeAsync() {
        await Services.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private sealed class DeletionConnection(DataOptions options) : DataConnection(options);

    private sealed class IdentityDbContext(DbContextOptions<IdentityDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) {
            model.Entity<SchemataUser>();
            model.Entity<SchemataRole>();
            model.Entity<SchemataUserClaim>();
            model.Entity<SchemataUserRole>();
            model.Entity<SchemataUserLogin>();
            model.Entity<SchemataUserToken>();
            model.Entity<SchemataRoleClaim>();
        }
    }
}
