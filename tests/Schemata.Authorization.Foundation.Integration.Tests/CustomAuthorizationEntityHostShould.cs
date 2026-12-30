using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Schemata.Abstractions.Entities;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;
using PrimaryKey = Schemata.Abstractions.Entities.PrimaryKeyAttribute;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
public class CustomAuthorizationEntityHostShould
{
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Register_Map_And_Cascade_Host_Clients_With_Default_Or_Custom_Security(bool linq, bool? securityFirst) {
        await using var host = await Host.CreateAsync(linq, securityFirst);

        string applicationName;
        using (var scope = host.Services.CreateScope()) {
            var services = scope.ServiceProvider;
            var mutation = services.GetRequiredService<IResourceMutation<Application>>();

            var application = new Application {
                Name         = "custom-client",
                ClientId     = "custom-client",
                RedirectUris = ["https://client.example/callback"],
            };
            Assert.Equal(MutationResult.Applied, await mutation.CreateAsync(application));
            applicationName = application.CanonicalName!;
            Assert.Equal("applications/custom-client", applicationName);

            var grants = services.GetRequiredService<IRepository<Grant>>();
            await grants.AddAsync(new() { Name = "custom-grant", Application = applicationName });
            await grants.CommitAsync();

            if (securityFirst is null) {
                var tokens = services.GetRequiredService<IRepository<SchemataToken>>();
                await tokens.AddAsync(new() { Name = "default-token", Application = applicationName });
                await tokens.CommitAsync();
            } else {
                var tokens = services.GetRequiredService<IRepository<Token>>();
                await tokens.AddAsync(new() { Name = "custom-token", Application = applicationName });
                await tokens.CommitAsync();

                await services.GetRequiredService<ISecurityStore<Security>>().CreateAsync(new() {
                    Name = "custom-security", Parent = applicationName, Kind = SecurityConstants.Kinds.Password,
                    Usage = SecurityConstants.Usages.Authentication, Status = SecurityConstants.Statuses.Valid,
                    Algorithm = SecurityConstants.Algorithms.Pbkdf2, Value = "unused-password-hash",
                });
            }
        }

        using (var scope = host.Services.CreateScope()) {
            var services = scope.ServiceProvider;
            var applications = services.GetRequiredService<IRepository<Application>>();
            var application  = await applications.SingleOrDefaultAsync(q => q.Where(a => a.Name == "custom-client"));
            Assert.NotNull(application);

            var grants = services.GetRequiredService<IRepository<Grant>>();
            Assert.Equal(1, await grants.CountAsync(q => q.Where(row => row.Application == applicationName)));
            if (securityFirst is null) {
                var tokens = services.GetRequiredService<IRepository<SchemataToken>>();
                Assert.Equal(1, await tokens.CountAsync(q => q.Where(row => row.Application == applicationName)));
            } else {
                var tokens = services.GetRequiredService<IRepository<Token>>();
                Assert.Equal(1, await tokens.CountAsync(q => q.Where(row => row.Application == applicationName)));
                var security = services.GetRequiredService<IRepository<Security>>();
                Assert.Equal(1, await security.CountAsync(q => q.Where(row => row.Parent == applicationName)));
            }

            var translator = services.GetRequiredService<IPairwiseSubjectTranslator>();
            var pairwise   = await translator.ToPairwiseAsync("users/alice", Caller("custom-client"));
            Assert.NotNull(pairwise);
            Assert.NotEqual("users/alice", pairwise);

            var mappings = services.GetRequiredService<IRepository<SubjectMapping>>();
            var mapping  = await mappings.SingleOrDefaultAsync(q => q.Where(m => m.Application == applicationName));
            Assert.NotNull(mapping);
            Assert.Equal("users/alice", mapping!.Subject);
            Assert.Equal(pairwise, mapping.PairwiseSubject);
            Assert.Equal("users/alice", await translator.ToCanonicalAsync(pairwise, Caller("custom-client")));
        }

        using (var scope = host.Services.CreateScope()) {
            var services    = scope.ServiceProvider;
            var application = await services.GetRequiredService<IRepository<Application>>()
                                            .SingleOrDefaultAsync(q => q.Where(a => a.Name == "custom-client"));
            Assert.Equal(MutationResult.Applied,
                await services.GetRequiredService<IResourceMutation<Application>>().DeleteAsync(application!));
        }

        using (var scope = host.Services.CreateScope()) {
            var services = scope.ServiceProvider;
            Assert.Equal(0, await services.GetRequiredService<IRepository<Application>>().CountAsync(q => q));
            Assert.Equal(0, await services.GetRequiredService<IRepository<Grant>>().CountAsync(q => q));
            if (securityFirst is null) {
                Assert.Equal(0, await services.GetRequiredService<IRepository<SchemataToken>>().CountAsync(q => q));
            } else {
                Assert.Equal(0, await services.GetRequiredService<IRepository<Token>>().CountAsync(q => q));
                Assert.Equal(0, await services.GetRequiredService<IRepository<Security>>().CountAsync(q => q));
            }
            Assert.Equal(0, await services.GetRequiredService<IRepository<SubjectMapping>>().CountAsync(q => q));
            Assert.Equal(0, await services.GetRequiredService<IRepository<SchemataApplication>>().CountAsync(q => q));
            Assert.Equal(0, await services.GetRequiredService<IRepository<SchemataAuthorization>>().CountAsync(q => q));
            Assert.Equal(0, await services.GetRequiredService<IRepository<SchemataScope>>().CountAsync(q => q));
            Assert.Equal(0, await services.GetRequiredService<IRepository<SchemataSubjectMapping>>().CountAsync(q => q));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discover_And_Issue_Using_The_Host_Security_And_Token_Stores(bool securityFirst) {
        const string issuer = "https://as.example";
        const string clientId = "host-client";
        const string keyId = "custom-signing-key";
        await using var host = await Host.CreateAsync(linq: false, securityFirst);

        using (var scope = host.Services.CreateScope()) {
            var services = scope.ServiceProvider;
            var application = new Application {
                Name = clientId, ClientId = clientId, TokenEndpointAuthMethod = ClientAuthMethods.ClientSecretBasic,
                SubjectType = SubjectTypes.Public,
                GrantTypes = [GrantTypes.ClientCredentials], Permissions = [PermissionPrefixes.Endpoint + Endpoints.Token],
            };
            Assert.Equal(MutationResult.Applied,
                await services.GetRequiredService<IResourceMutation<Application>>().CreateAsync(application));
            var securities = services.GetRequiredService<ISecurityStore<Security>>();

            using var key = RSA.Create(2048);
            await securities.CreateAsync(new() {
                Name = "signing", Parent = SecurityParents.Issuer(issuer), Kid = keyId, Kind = SecurityConstants.Kinds.PrivateKey,
                Usage = SecurityConstants.Usages.Signing, Algorithm = SecurityConstants.Algorithms.Rsa,
                Status = SecurityConstants.Statuses.Valid, Value = key.ExportPkcs8PrivateKeyPem(),
            });
            var password = new Security {
                Name = "password", Parent = SecurityParents.Application(application), Kind = SecurityConstants.Kinds.Password,
                Usage = SecurityConstants.Usages.Authentication, Algorithm = SecurityConstants.Algorithms.Pbkdf2,
                Status = SecurityConstants.Statuses.Valid,
            };
            password.Value = await services.GetRequiredService<ISecretVerifier>().HashAsync(password, "host-secret");
            await securities.CreateAsync(password);
        }

        await host.StartAsync();
        using var client = host.CreateClient();
        using var discovery = await client.GetAsync("/.well-known/openid-configuration");
        Assert.Equal(HttpStatusCode.OK, discovery.StatusCode);
        using var document = JsonDocument.Parse(await discovery.Content.ReadAsStringAsync());
        Assert.Equal(issuer, document.RootElement.GetProperty("issuer").GetString());
        Assert.Equal(issuer + "/.well-known/jwks", document.RootElement.GetProperty("jwks_uri").GetString());
        Assert.Equal(issuer + Endpoints.Authorize, document.RootElement.GetProperty("authorization_endpoint").GetString());
        Assert.Equal(issuer + Endpoints.Token, document.RootElement.GetProperty("token_endpoint").GetString());
        Assert.Contains(document.RootElement.GetProperty("subject_types_supported").EnumerateArray(),
            entry => entry.GetString() == SubjectTypes.Pairwise);

        using var jwks = await client.GetAsync(document.RootElement.GetProperty("jwks_uri").GetString());
        Assert.Equal(HttpStatusCode.OK, jwks.StatusCode);
        using var keys = JsonDocument.Parse(await jwks.Content.ReadAsStringAsync());
        Assert.Equal(keyId, Assert.Single(keys.RootElement.GetProperty("keys").EnumerateArray()).GetProperty("kid").GetString());

        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoints.Token) {
            Content = new FormUrlEncodedContent([new(Parameters.GrantType, GrantTypes.ClientCredentials)]),
        };
        request.Headers.Authorization = new(Schemes.Basic, Convert.ToBase64String(Encoding.UTF8.GetBytes(clientId + ":host-secret")));
        using var issued = await client.SendAsync(request);
        var payload = await issued.Content.ReadAsStringAsync();
        Assert.True(issued.StatusCode == HttpStatusCode.OK, $"{issued.StatusCode}: {payload}");
        using var body = JsonDocument.Parse(payload);
        var serialized = Assert.IsType<string>(body.RootElement.GetProperty("access_token").GetString());
        var jwt = new JsonWebToken(serialized);
        Assert.Equal(keyId, jwt.Kid);
        Assert.Equal("applications/host-client", jwt.Subject);

        using var persisted = host.Services.CreateScope();
        var rows = await persisted.ServiceProvider.GetRequiredService<IRepository<Token>>()
                                  .ListAsync(q => q.Where(token => token.Application == "applications/host-client"))
                                  .ToListAsync();
        var row = Assert.Single(rows);
        Assert.Equal(TokenTypes.AccessToken, row.Type);
        Assert.Equal(serialized, row.ReferenceId);
    }

    private static System.Security.Claims.ClaimsPrincipal Caller(string clientId) {
        return new(new System.Security.Claims.ClaimsIdentity(
            [new(Claims.ClientId, clientId)], "grant"));
    }

    [System.ComponentModel.DataAnnotations.Schema.Table("CustomApplications")]
    [CanonicalName("applications/{application}")]
    [PrimaryKey(nameof(Uid))]
    public class Application : SchemataApplication, ISoftDelete
    {
        public DateTime? DeleteTime { get; set; }
        public DateTime? PurgeTime  { get; set; }
    }

    [System.ComponentModel.DataAnnotations.Schema.Table("CustomGrants")]
    [CanonicalName("authorizations/{authorization}")]
    [PrimaryKey(nameof(Uid))]
    public class Grant : SchemataAuthorization, ISoftDelete
    {
        public DateTime? DeleteTime { get; set; }
        public DateTime? PurgeTime  { get; set; }
    }

    [System.ComponentModel.DataAnnotations.Schema.Table("CustomScopes")]
    [CanonicalName("scopes/{scope}")]
    [PrimaryKey(nameof(Uid))]
    public class Scope : SchemataScope;

    [System.ComponentModel.DataAnnotations.Schema.Table("CustomSubjectMappings")]
    [CanonicalName("subjectMappings/{subjectMapping}")]
    [PrimaryKey(nameof(Uid))]
    public class SubjectMapping : SchemataSubjectMapping;

    [System.ComponentModel.DataAnnotations.Schema.Table("CustomSecurity")]
    [CanonicalName("securities/{security}")]
    [PrimaryKey(nameof(Uid))]
    public class Security : SchemataSecurity;

    [System.ComponentModel.DataAnnotations.Schema.Table("CustomTokens")]
    [CanonicalName("tokens/{token}")]
    [PrimaryKey(nameof(Uid))]
    public class Token : SchemataToken;

    public sealed class Context(DbContextOptions<Context> options) : DbContext(options) {
        protected override void OnModelCreating(ModelBuilder model) {
            model.Entity<Application>().HasBaseType((Type?)null);
            model.Entity<Grant>().HasBaseType((Type?)null);
            model.Entity<Scope>().HasBaseType((Type?)null);
            model.Entity<SubjectMapping>().HasBaseType((Type?)null);
            model.Entity<Security>().HasBaseType((Type?)null);
            model.Entity<Token>().HasBaseType((Type?)null);
            model.Entity<SchemataApplication>();
            model.Entity<SchemataAuthorization>();
            model.Entity<SchemataScope>();
            model.Entity<SchemataSubjectMapping>();
            model.Entity<SchemataToken>();
            model.Entity<SchemataSecurity>();
        }
    }

    public sealed class Connection(DataOptions options) : DataConnection(options);

    private sealed class Host(WebApplication app, string path) : IAsyncDisposable {
        public IServiceProvider Services => app.Services;

        public Task StartAsync() => app.StartAsync();

        public HttpClient CreateClient() => app.GetTestClient();

        internal static async Task<Host> CreateAsync(bool linq, bool? securityFirst) {
            var path = Path.Combine(Path.GetTempPath(), $"schemata-custom-host-{Guid.NewGuid():N}.db");
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            if (linq) {
                var mappings = new MappingSchema();
                mappings.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
                var options = new DataOptions().UseSQLite($"Data Source={path};Pooling=False").UseMappingSchema(mappings);
                builder.Services.AddSingleton<Func<Connection>>(_ => () => new(options));
                using var db = new Connection(options);
                db.CreateTable<Application>();
                db.CreateTable<Grant>();
                db.CreateTable<Scope>();
                db.CreateTable<SubjectMapping>();
                db.CreateTable<Security>();
                db.CreateTable<Token>();
                db.CreateTable<SchemataApplication>();
                db.CreateTable<SchemataAuthorization>();
                db.CreateTable<SchemataScope>();
                db.CreateTable<SchemataSubjectMapping>();
                db.CreateTable<SchemataToken>();
                db.CreateTable<SchemataSecurity>();
            } else {
                builder.Services.AddDbContextFactory<Context>(o => o.UseSqlite($"Data Source={path};Pooling=False")
                    .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            }

            builder.UseSchemata(schema => {
                Register<Application>(schema.Services, linq);
                Register<Grant>(schema.Services, linq);
                Register<Scope>(schema.Services, linq);
                Register<SubjectMapping>(schema.Services, linq);
                Register<Security>(schema.Services, linq);
                Register<Token>(schema.Services, linq);
                Register<SchemataApplication>(schema.Services, linq);
                Register<SchemataAuthorization>(schema.Services, linq);
                Register<SchemataScope>(schema.Services, linq);
                Register<SchemataSubjectMapping>(schema.Services, linq);
                Register<SchemataToken>(schema.Services, linq);
                Register<SchemataSecurity>(schema.Services, linq);
                TestResourceTypeResolver.AddResourceTypeResolver(schema.Services,
                    typeof(TestSubject), typeof(Application), typeof(Grant), typeof(Scope), typeof(SubjectMapping),
                    securityFirst is null ? typeof(SchemataToken) : typeof(Token),
                    securityFirst is null ? typeof(SchemataSecurity) : typeof(Security));
                schema.Services.TryAddEnumerable(
                    ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SubjectMapping>, ResourceNameAdvisor<SubjectMapping>>());
                schema.Services.TryAddEnumerable(
                    ServiceDescriptor.Scoped<IRepositoryAddAdvisor<Token>, ResourceNameAdvisor<Token>>());
                schema.Services.AddHttpClient();
                schema.Services.AddMemoryCacheProvider();

                schema.UseWellKnown();
                if (securityFirst is null) schema.UseSecurity();
                else if (securityFirst.Value) schema.UseSecurity<Security, Token>();
                schema.UseAuthorization<Application, Grant, Scope, SubjectMapping>(o => {
                          o.Issuer = "https://as.example";
                          o.InteractionUri = "https://as.example/interact";
                          o.SubjectType = SubjectTypes.Pairwise;
                          o.PairwiseSalt = "custom-salt";
                          o.AccessTokenFormat = TokenFormats.Jwt;
                      })
                      .UsePairwiseSubjects()
                      .UseAuthorizationCodeFlow()
                      .UseClientCredentialsFlow();
                if (securityFirst is false) schema.UseSecurity<Security, Token>();
            });

            var app = builder.Build();
            if (!linq) {
                await using var db = await app.Services.GetRequiredService<IDbContextFactory<Context>>().CreateDbContextAsync();
                await db.Database.EnsureCreatedAsync();
            }

            return new(app, path);
        }

        private static void Register<T>(IServiceCollection services, bool linq) where T : class {
            if (linq) services.AddRepository<T, LinqToDbRepository<Connection, T>>();
            else services.AddRepository<T, EfCoreRepository<Context, T>>();
        }

        public async ValueTask DisposeAsync() {
            await app.DisposeAsync();
            File.Delete(path);
        }
    }
}
