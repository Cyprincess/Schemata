using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Authorization.Foundation.Extensions;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Security.Skeleton.Entities;
using Xunit;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class TokenResourceMutationShould
{
    [Theory]
    [InlineData(false, "application")]
    [InlineData(true, "application")]
    [InlineData(false, "parent")]
    [InlineData(true, "parent")]
    [InlineData(false, "grant")]
    [InlineData(true, "grant")]
    [InlineData(false, "granted_application")]
    [InlineData(true, "granted_application")]
    public async Task Preview_Rejects_The_Same_Unavailable_Publication_Owner_As_Live_Write(bool update, string link) {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await using var services = await StartAsync(connection);
        await using var scope = services.CreateAsyncScope();
        var owner = scope.ServiceProvider.GetRequiredService<IResourceMutation<SchemataToken>>();
        var grant = new SchemataAuthorization { Name = "orphaned", Application = "applications/missing" };
        await scope.ServiceProvider.GetRequiredService<IResourceMutation<SchemataAuthorization>>().CreateAsync(grant);
        var token = new SchemataToken { Name = "token", ReferenceId = "token" };
        if (update) {
            Assert.Equal(MutationResult.Applied, await owner.CreateAsync(token));
        }
        var before = await ReadTokenAsync(services);
        var operation = update ? Operations.Update : Operations.Create;
        var errorResource = link == "grant" ? "authorizations/missing" : "applications/missing";
        switch (link) {
            case "application": token.Application = errorResource; break;
            case "parent": token.Parent = errorResource; break;
            case "grant": token.Authorization = errorResource; break;
            case "granted_application": token.Authorization = grant.CanonicalName; break;
        }

        var preview = await Assert.ThrowsAsync<AbortedException>(() => owner.ValidateAsync(token, operation));
        var live = await Assert.ThrowsAsync<AbortedException>(() => update ? owner.UpdateAsync(token) : owner.CreateAsync(token));

        Assert.Equal((live.Status, live.Code), (preview.Status, preview.Code));
        var previewResource = Assert.Single(preview.Details!.OfType<ResourceInfoDetail>());
        var liveResource = Assert.Single(live.Details!.OfType<ResourceInfoDetail>());
        Assert.Equal(errorResource, previewResource.ResourceName);
        Assert.Equal((liveResource.ResourceType, liveResource.ResourceName), (previewResource.ResourceType, previewResource.ResourceName));
        var after = await ReadTokenAsync(services);
        Assert.Equal((before?.Timestamp, before?.Application, before?.Parent, before?.Authorization),
            (after?.Timestamp, after?.Application, after?.Parent, after?.Authorization));
        Assert.Equal(update, after is not null);
    }

    [Fact]
    public async Task Preview_With_Live_Publication_Owners_Does_Not_Persist_The_Token() {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await using var services = await StartAsync(connection);
        await using var scope = services.CreateAsyncScope();
        var application = new SoftApplication { Name = "active", ClientId = "active" };
        await scope.ServiceProvider.GetRequiredService<IResourceMutation<SoftApplication>>().CreateAsync(application);
        var grant = new SchemataAuthorization { Name = "grant", Application = application.CanonicalName };
        await scope.ServiceProvider.GetRequiredService<IResourceMutation<SchemataAuthorization>>().CreateAsync(grant);
        var token = new SchemataToken { Name = "token", ReferenceId = "token", Authorization = grant.CanonicalName };
        var owner = scope.ServiceProvider.GetRequiredService<IResourceMutation<SchemataToken>>();

        Assert.Equal(AdviseResult.Continue, await owner.ValidateAsync(token, Operations.Create));
        Assert.Null(await ReadTokenAsync(services));
        Assert.Equal(MutationResult.Applied, await owner.CreateAsync(token));
        Assert.Equal(grant.CanonicalName, (await ReadTokenAsync(services))?.Authorization);

        application.DeleteTime = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var appOwner = scope.ServiceProvider.GetRequiredService<IResourceMutation<SoftApplication>>();
        Assert.Equal(AdviseResult.Continue, await appOwner.ValidateAsync(application, Operations.Update));
        Assert.Equal(grant.CanonicalName, (await ReadTokenAsync(services))?.Authorization);
        Assert.Equal(MutationResult.Applied, await appOwner.UpdateAsync(application));
        Assert.Null(await ReadTokenAsync(services));

        token.Authorization = null;
        token.Application = application.CanonicalName;
        await Assert.ThrowsAsync<AbortedException>(() => owner.ValidateAsync(token, Operations.Create));
        await Assert.ThrowsAsync<AbortedException>(() => owner.CreateAsync(token));
        Assert.Null(await ReadTokenAsync(services));
    }

    [Fact]
    public async Task Application_Soft_Delete_Without_Canonical_Name_Is_Rejected_Before_Cleanup_In_Both_Modes() {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await using var services = await StartAsync(connection);
        await using var scope = services.CreateAsyncScope();
        var owner = scope.ServiceProvider.GetRequiredService<IResourceMutation<SoftApplication>>();
        var application = new SoftApplication { Name = "active", ClientId = "active" };
        Assert.Equal(MutationResult.Applied, await owner.CreateAsync(application));
        application.CanonicalName = null;
        application.DeleteTime = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var preview = await Assert.ThrowsAsync<InvalidOperationException>(() => owner.ValidateAsync(application, Operations.Update));
        var live = await Assert.ThrowsAsync<InvalidOperationException>(() => owner.UpdateAsync(application));
        Assert.Equal(live.Message, preview.Message);
        await using var db = await services.GetRequiredService<IDbContextFactory<Database>>().CreateDbContextAsync();
        var stored = await db.Set<SoftApplication>().SingleAsync();
        Assert.Equal("applications/active", stored.CanonicalName);
        Assert.Null(stored.DeleteTime);
    }

    private static async Task<ServiceProvider> StartAsync(SqliteConnection connection) {
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContextFactory<Database>(options => options.UseSqlite(connection)
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SoftApplication, EfCoreRepository<Database, SoftApplication>>();
        services.AddRepository<SchemataAuthorization, EfCoreRepository<Database, SchemataAuthorization>>();
        services.AddRepository<SchemataSecurity, EfCoreRepository<Database, SchemataSecurity>>();
        services.AddRepository<SchemataToken, EfCoreRepository<Database, SchemataToken>>();
        services.AddAuthorizationExecution<SoftApplication, SchemataAuthorization, SchemataScope, SchemataSubjectMapping, SchemataSecurity, SchemataToken>();
        var provider = services.BuildServiceProvider();
        await using var db = await provider.GetRequiredService<IDbContextFactory<Database>>().CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        return provider;
    }

    private static async Task<SchemataToken?> ReadTokenAsync(IServiceProvider services) {
        await using var db = await services.GetRequiredService<IDbContextFactory<Database>>().CreateDbContextAsync();
        return await db.Set<SchemataToken>().SingleOrDefaultAsync();
    }

    [CanonicalName("applications/{application}")]
    public sealed class SoftApplication : SchemataApplication, ISoftDelete
    {
        public DateTime? DeleteTime { get; set; }
        public DateTime? PurgeTime { get; set; }
    }

    private sealed class Database(DbContextOptions<Database> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) {
            model.Entity<SoftApplication>();
            model.Entity<SchemataAuthorization>();
            model.Entity<SchemataSecurity>();
            model.Entity<SchemataToken>();
        }
    }
}
