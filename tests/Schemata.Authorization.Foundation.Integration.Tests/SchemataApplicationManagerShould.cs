using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Authorization.Foundation.Managers;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public class SchemataApplicationManagerShould
{
    [Fact]
    public async Task Persist_Full_Dcr_Client_Metadata_Round_Trip() {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        var services = new ServiceCollection();
        services.AddDbContextFactory<ApplicationDbContext>(options => options
                     .UseSqlite(connection)
                     .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataApplication, EfCoreRepository<ApplicationDbContext, SchemataApplication>>();

        await using var root = services.BuildServiceProvider();

        await using (var db = root.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext()) {
            await db.Database.EnsureCreatedAsync();
        }

        var app = new SchemataApplication {
            ClientId                  = "dcr-full",
            ClientName                = "My SPA",
            Name                      = "client-resource",
            RedirectUris              = ["https://rp.example/cb"],
            Contacts                  = ["admin@rp.example", "tech@rp.example"],
            LogoUri                   = "https://rp.example/logo.png",
            ClientUri                 = "https://rp.example",
            PolicyUri                 = "https://rp.example/privacy",
            TosUri                    = "https://rp.example/terms",
            GrantTypes                = [GrantTypes.AuthorizationCode, GrantTypes.RefreshToken],
            ResponseTypes             = [ResponseTypes.Code],
            Scope                     = "openid profile",
            TokenEndpointAuthMethod   = ClientAuthMethods.ClientSecretPost,
            RequireAuthTime           = true,
            DefaultMaxAge             = "3600",
            DefaultAcrValues          = ["urn:example:acr:silver"],
            InitiateLoginUri          = "https://rp.example/login",
            SoftwareId                = "4NRB1-0XZGZ-Y09VD-2J8BX",
            SoftwareVersion           = "1.2.3",
            SoftwareStatement         = "eyJhbGciOiJSUzI1NiJ9.eyJpc3MiOiJodHRwczovL3NvZnR3YXJlLmV4YW1wbGUifQ.sig",
            AuthorizationDetailsTypes = ["payment_initiation"],
            RequirePushedAuthorizationRequests = true,
            RequestObjectSigningAlg = SigningAlgorithms.RsaSha256,
            RequireSignedRequestObject  = true,
            DpopBoundAccessTokens       = true,
        };

        await using (var scope = root.CreateAsyncScope()) {
            var manager = new SchemataApplicationManager<SchemataApplication, SchemataAuthorization>(
                scope.ServiceProvider,
                scope.ServiceProvider.GetRequiredService<IResourceMutation<SchemataApplication>>());

            await manager.CreateAsync(app);
        }

        SchemataApplication? loaded;
        await using (var scope = root.CreateAsyncScope()) {
            var manager = new SchemataApplicationManager<SchemataApplication, SchemataAuthorization>(
                scope.ServiceProvider,
                scope.ServiceProvider.GetRequiredService<IResourceMutation<SchemataApplication>>());

            loaded = await manager.FindByClientIdAsync("dcr-full");
        }

        Assert.NotNull(loaded);
        Assert.NotSame(app, loaded);
        Assert.Equal("client-resource", loaded.Name);
        Assert.Equal("dcr-full", loaded.ClientId);
        Assert.Equal("My SPA", loaded.ClientName);
        Assert.Equal(app.RedirectUris, loaded.RedirectUris);
        Assert.Equal(app.Contacts, loaded.Contacts);
        Assert.Equal(app.LogoUri, loaded.LogoUri);
        Assert.Equal(app.ClientUri, loaded.ClientUri);
        Assert.Equal(app.PolicyUri, loaded.PolicyUri);
        Assert.Equal(app.TosUri, loaded.TosUri);
        Assert.Equal(app.GrantTypes, loaded.GrantTypes);
        Assert.Equal(app.ResponseTypes, loaded.ResponseTypes);
        Assert.Equal("openid profile", loaded.Scope);
        Assert.Equal(ClientAuthMethods.ClientSecretPost, loaded.TokenEndpointAuthMethod);
        Assert.Equal(app.RequireAuthTime, loaded.RequireAuthTime);
        Assert.Equal(app.DefaultMaxAge, loaded.DefaultMaxAge);
        Assert.Equal(app.DefaultAcrValues, loaded.DefaultAcrValues);
        Assert.Equal(app.InitiateLoginUri, loaded.InitiateLoginUri);
        Assert.Equal(app.SoftwareId, loaded.SoftwareId);
        Assert.Equal(app.SoftwareVersion, loaded.SoftwareVersion);
        Assert.Equal(app.SoftwareStatement, loaded.SoftwareStatement);
        Assert.Equal(app.AuthorizationDetailsTypes, loaded.AuthorizationDetailsTypes);
        Assert.Equal(app.RequirePushedAuthorizationRequests, loaded.RequirePushedAuthorizationRequests);
        Assert.Equal(app.RequestObjectSigningAlg, loaded.RequestObjectSigningAlg);
        Assert.Equal(app.RequireSignedRequestObject, loaded.RequireSignedRequestObject);
        Assert.True(loaded.DpopBoundAccessTokens);

        // Admission runs against the reloaded entity, so the persisted typed fields are the
        // ones the runtime enforces.
        var read = new SchemataApplicationManager<SchemataApplication, SchemataAuthorization>(
            new Mock<System.IServiceProvider>().Object,
            new Mock<IResourceMutation<SchemataApplication>>().Object);
        Assert.True(await read.HasGrantTypeAsync(loaded, GrantTypes.RefreshToken));
        Assert.False(await read.HasGrantTypeAsync(loaded, GrantTypes.ClientCredentials));
        Assert.True(await read.HasResponseTypeAsync(loaded, ResponseTypes.Code));
        Assert.False(await read.HasResponseTypeAsync(loaded, ResponseTypes.Token));
        Assert.True(await read.HasScopeAsync(loaded, Scopes.Profile));
        Assert.False(await read.HasScopeAsync(loaded, "admin"));
    }

    private sealed class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : DbContext(options)
    {
        public DbSet<SchemataApplication> Applications { get; set; } = null!;
    }
}
