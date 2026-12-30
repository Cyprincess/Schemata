using System;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;
using Schemata.Core.Linking;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Flow.Foundation.Linking;
using Schemata.Flow.Http.Linking;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Tests.FlowTransport;
using Schemata.Transport.Http.Linking;
using Xunit;

namespace Schemata.Flow.Http.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class PackageLinkShould
{
    [Fact]
    public async Task Token_Response_Links_To_The_Packaged_Process_And_Spawner() {
        var cs = $"Data Source=packaged-flow-{Guid.NewGuid():n};Mode=Memory;Cache=Shared";
        await using var keepAlive = new SqliteConnection(cs);
        await keepAlive.OpenAsync();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.UseSchemata(schema => {
            schema.UseMapster();
            schema.UseFlow<PackagedProcess, PackagedToken, SchemataProcessTransition, SchemataProcessCompensation,
                SchemataProcessParticipant, SchemataProcessSource, SchemataFlowEffectIntent>().MapHttp();
            schema.Services.AddDbContextFactory<PackageDatabase>(options => options.UseSqlite(cs)
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            schema.Services.AddRepository<PackagedProcess, EfCoreRepository<PackageDatabase, PackagedProcess>>();
            schema.Services.AddRepository<PackagedToken, EfCoreRepository<PackageDatabase, PackagedToken>>();
        });
        await using var app = builder.Build();
        using (var seed = app.Services.CreateScope()) {
            var database = seed.ServiceProvider.GetRequiredService<PackageDatabase>();
            await database.Database.EnsureCreatedAsync();
            database.Add(new PackagedProcess {
                Uid = Guid.NewGuid(), Name = "process", CanonicalName = "processes/process",
                DefinitionName = "orders", DefinitionVersion = "two", State = "Running",
            });
            database.AddRange(new PackagedToken {
                Uid = Guid.NewGuid(), Name = "token", CanonicalName = "processes/process/tokens/token",
                Process = "processes/process", Spawner = "processes/process/tokens/root", ScopeName = "", StateName = "task",
            }, new PackagedToken {
                Uid = Guid.NewGuid(), Name = "root", CanonicalName = "processes/process/tokens/root",
                Process = "processes/process", ScopeName = "", StateName = "task",
            });
            await database.SaveChangesAsync();
        }
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/v1/flowv1/processes/process/tokens/token");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var links = LinkHeader.Parse(string.Join(", ", response.Headers.GetValues(LinkHeader.Name)), response.RequestMessage!.RequestUri);
        var parent = Assert.Single(links, link => link.Rel == "up");
        var process = Assert.Single(links, link => link.Title == "process");
        var spawner = Assert.Single(links, link => link.Rel == "related" && link.Title == "spawner");
        Assert.Equal("/v1/flowv1/processes/process", new Uri(client.BaseAddress!, parent.Target).AbsolutePath);
        Assert.Equal(parent.Target, process.Target);
        Assert.Equal("/v1/flowv1/processes/process/tokens/root", new Uri(client.BaseAddress!, spawner.Target).AbsolutePath);
        using var followedProcess = await client.GetAsync(process.Target);
        using var followedSpawner = await client.GetAsync(spawner.Target);
        Assert.Equal(HttpStatusCode.OK, followedProcess.StatusCode);
        Assert.Equal(HttpStatusCode.OK, followedSpawner.StatusCode);
    }

    [Fact]
    public void Suppress_Definitions_Link_When_The_Endpoint_Is_Not_Mapped() {
        var registry = new ResourceRegistry();
        registry.Add(new ResourceAttribute(typeof(PackagedProcess)) { Operations = [Operations.List] }, []);
        var process = new PackagedProcess { CanonicalName = "processes/process", DefinitionName = "orders", DefinitionVersion = "two" };
        var context = new LinkContext(new ResourceInstanceTarget(typeof(PackagedProcess), process.CanonicalName), process, registry.GetResource(typeof(PackagedProcess)));
        var contributor = new FlowLinkContributor<PackagedProcess, PackagedToken, SchemataProcessTransition>();
        var definitions = Assert.Single(contributor.GetLinks(context));
        var target = Assert.IsType<DomainOperationTarget>(definitions.Target);
        Assert.Equal(FlowConstants.LinkOperations.Definitions, target.Operation);
        Assert.Equal("orders", target.Parameters!["definitionName"]);
        Assert.Equal("two", target.Parameters["definitionVersion"]);
        var http = new HttpLinkProjector([registry], [new FlowLinkRouteProvider([])]);
        Assert.Null(http.Project(definitions, context, new DefaultHttpContext().Request));
    }

    private sealed class PackageDatabase(DbContextOptions<PackageDatabase> options) : DbContext(options)
    {
        public DbSet<PackagedProcess> Processes => Set<PackagedProcess>();
        public DbSet<PackagedToken> Tokens => Set<PackagedToken>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) {
            modelBuilder.Entity<PackagedProcess>().Ignore(process => process.DisplayNames);
            modelBuilder.Entity<PackagedProcess>().Ignore(process => process.Descriptions);
        }
    }
}
