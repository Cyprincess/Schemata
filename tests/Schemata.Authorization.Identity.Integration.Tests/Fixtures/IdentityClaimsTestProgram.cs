using System;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Authorization.Identity.Integration.Tests.Fixtures;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Schemata.Tests.AuthorizationScim;

var builder = WebApplication.CreateBuilder(args);
if (builder.Configuration[AuthorizationScimTestHost.HostSetting] == "true") {
    await AuthorizationScimTestHost.RunAsync(builder);
    return;
}
const string issuer = "https://localhost";
using var connection = new SqliteConnection("Data Source=:memory:");
connection.Open();

builder.UseSchemata(schema => {
    var services = schema.Services;
    SchemataRepositoryBuilder AddRepository<TEntity>() where TEntity : class, new() {
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<TEntity>, ResourceNameAdvisor<TEntity>>());
        return services.AddRepository<TEntity, EfCoreRepository<IdentityClaimsDbContext, TEntity>>();
    }

    AddRepository<SchemataApplication>().UseEntityFrameworkCore<IdentityClaimsDbContext>((_, db) => db.UseSqlite(connection)
        .ReplaceService<IModelCustomizer, SchemataModelCustomizer>()).WithUnitOfWork<IdentityClaimsDbContext>();
    AddRepository<SchemataAuthorization>();
    AddRepository<SchemataScope>();
    AddRepository<SchemataSecurity>();
    AddRepository<SchemataToken>();
    AddRepository<SchemataUser>();
    AddRepository<SchemataRole>();
    AddRepository<SchemataUserClaim>();
    AddRepository<SchemataRoleClaim>();
    AddRepository<SchemataUserLogin>();
    AddRepository<SchemataUserToken>();
    AddRepository<SchemataUserRole>();

    services.AddMemoryCacheProvider();
    schema.UseWellKnown();
    schema.UseSecurity();
    schema.UseIdentity();
    schema.UseAuthorization(options => {
              options.Issuer = issuer;
              options.InteractionUri = issuer + "/interact";
          })
          .UseAuthorizationCodeFlow()
          .UseResourceOwnerPasswordFlow()
          .UseSessionManagement()
          .UseUserInfo()
          .UseIdentity<SchemataUser>();
    schema.UseAuthentication((AuthenticationBuilder _) => { });
});

var app = builder.Build();
await using (var scope = app.Services.CreateAsyncScope()) {
    var services = scope.ServiceProvider;
    await using var db = await services.GetRequiredService<IDbContextFactory<IdentityClaimsDbContext>>().CreateDbContextAsync();
    await db.Database.EnsureCreatedAsync();
    var keys = services.GetRequiredService<ISecurityStore<SchemataSecurity>>();
    foreach (var usage in new[] { SecurityConstants.Usages.Signing, SecurityConstants.Usages.Encryption }) {
        using var rsa = RSA.Create(2048);
        await keys.CreateAsync(new() {
            Parent = SecurityParents.Issuer(issuer), Name = "issuer-" + usage, Kid = "issuer-" + usage,
            Kind = SecurityConstants.Kinds.PrivateKey, Usage = usage,
            Algorithm = SecurityConstants.Algorithms.Rsa, Value = rsa.ExportPkcs8PrivateKeyPem(),
            Status = SecurityConstants.Statuses.Valid,
        });
    }
}

await app.RunAsync();

namespace Schemata.Authorization.Identity.Integration.Tests.Fixtures
{
    public sealed class IdentityClaimsTestProgram;

    internal sealed class IdentityClaimsHost : WebApplicationFactory<IdentityClaimsTestProgram>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) {
            builder.UseContentRoot(AppContext.BaseDirectory);
        }
    }

    internal sealed class IdentityClaimsDbContext(DbContextOptions<IdentityClaimsDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) {
            model.Entity<SchemataApplication>();
            model.Entity<SchemataAuthorization>();
            model.Entity<SchemataScope>();
            model.Entity<SchemataSecurity>();
            model.Entity<SchemataToken>();
            model.Entity<SchemataUser>();
            model.Entity<SchemataRole>();
            model.Entity<SchemataUserClaim>();
            model.Entity<SchemataRoleClaim>();
            model.Entity<SchemataUserLogin>();
            model.Entity<SchemataUserToken>();
            model.Entity<SchemataUserRole>();
        }
    }
}
