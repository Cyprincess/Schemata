using System.Security.Claims;
using System.Threading.Tasks;
using Mapster;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Dispatch;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Mapping.Skeleton;
using Schemata.Resource.Integration.Tests.Fixtures;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Tests.ResourceTransport;
using Xunit;

namespace Schemata.Resource.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ResourceTargetBindingShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shared_Message_Verbs_Authorize_And_Mutate_Their_Own_Targets(bool reverse) {
        const string record = ParentedRecordActions.Record;
        const string sibling = ParentedRecordActions.Sibling;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCacheProvider();
        services.AddSchemataJsonSerializer(_ => { });
        services.AddDbContextFactory<Database>(options =>
            options.UseSqlite(connection).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<ParentedRecord, EfCoreRepository<Database, ParentedRecord>>();
        services.AddSingleton<ISimpleMapper>(new Schemata.Mapping.Mapster.SimpleMapper(new TypeAdapterConfig()));
        services.AddParentedRecordCreateAccess();
        ParentedRecordActions.AddPolicy(services);
        var options = new SchemataOptions();
        new SchemataResourceBuilder(options, services)
            .Use<ParentedRecord, ParentedRecordRequest, ParentedRecord, ParentedRecord>([],
                registration => registration.Methods = ParentedRecordActions.Methods<Database>(reverse))
            .WithAuthorization<ParentedRecord>();
        services.AddSchemataResources(options);
        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IDbContextFactory<Database>>();
        await using (var seed = await factory.CreateDbContextAsync()) {
            await seed.Database.EnsureCreatedAsync();
            await ParentedRecordActions.SeedAsync(seed);
        }
        await using var scope = provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var principal = new ClaimsPrincipal(new ClaimsIdentity([], "TestScheme"));

        await SendAsync("mark", record, new() { CanonicalName = sibling });
        await SendAsync("markAll", null, new() { Parent = "parents/allowed", CanonicalName = record }, "parents/sibling");
        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            SendAsync("markAll", null, new() { Parent = "parents/sibling" }, "parents/allowed"));
        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            SendAsync("markAll", null, new() { Parent = "parents/sibling" }));
        await Assert.ThrowsAsync<ValidationException>(() => SendAsync("mark", null, new() { Parent = "parents/allowed" }));

        await using var db = await factory.CreateDbContextAsync();
        Assert.Equal("initial:instance", (await db.Records.SingleAsync(row => row.CanonicalName == record)).Note);
        Assert.Equal("initial:collection", (await db.Records.SingleAsync(row => row.CanonicalName == sibling)).Note);

        Task<ParentedRecord> SendAsync(string verb, string? name, ParentedRecordAction request, string? parent = null) =>
            dispatcher.SendAsync<ResourceMethodRequest<ParentedRecord, ParentedRecordAction, ParentedRecord>, ParentedRecord>(
                new(verb, name, request, principal, parent));
    }

    private sealed class Database(DbContextOptions<Database> options) : DbContext(options)
    {
        public DbSet<ParentedRecord> Records => Set<ParentedRecord>();
    }
}
