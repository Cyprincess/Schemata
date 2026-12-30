using System;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Authorization.Foundation.Controllers;
using Schemata.Authorization.Foundation.Integration.Tests.Fixtures;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Schemata.Tests.AuthorizationScim;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

var builder = WebApplication.CreateBuilder(args);
if (builder.Configuration[AuthorizationScimTestHost.HostSetting] == "true") {
    await AuthorizationScimTestHost.RunAsync(builder);
    return;
}
if (string.Equals(builder.Configuration[ProtocolTestHost.HostSetting], "true", StringComparison.Ordinal)) {
    await ProtocolTestHost.RunAsync(builder);
    return;
}

var logout = builder.Environment.EnvironmentName == "Logout";
var navigation = builder.Environment.EnvironmentName is "Navigation" or "NavigationWithIssuerPath";
var issuer = builder.Environment.EnvironmentName == "NavigationWithIssuerPath"
    ? "https://localhost/issuer"
    : "https://localhost";
using var connection = new SqliteConnection("Data Source=:memory:");
connection.Open();

builder.UseSchemata(schema => {
    var services = schema.Services;
    services.AddMemoryCacheProvider();
    SchemataRepositoryBuilder AddRepository<TEntity>() where TEntity : class, new() {
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<TEntity>, ResourceNameAdvisor<TEntity>>());
        return services.AddRepository<TEntity, EfCoreRepository<LogoutDbContext, TEntity>>();
    }

    AddRepository<SchemataApplication>().UseEntityFrameworkCore<LogoutDbContext>((_, db) => db.UseSqlite(connection)
        .ReplaceService<IModelCustomizer, SchemataModelCustomizer>()).WithUnitOfWork<LogoutDbContext>();
    AddRepository<SchemataAuthorization>();
    AddRepository<SchemataScope>();
    AddRepository<SchemataToken>();
    AddRepository<SchemataSecurity>();
    AddRepository<SchemataSubjectMapping>();

    schema.UseWellKnown();
    schema.UseSecurity();
    var authorization = schema.UseAuthorization(o => {
        o.Issuer = issuer;
        o.InteractionUri = builder.Environment.EnvironmentName == "NavigationWithIssuerPath"
            ? issuer + "/interact"
            : "https://localhost/interact";
    }).UseEndSession();
    authorization.UseSessionManagement();
    schema.UseAuthentication((AuthenticationBuilder _) => { });

    if (navigation) {
        authorization.UseAuthorizationCodeFlow().UseImplicitFlow().UseClientCredentialsFlow();
        schema.UseCors(cors => cors.AddDefaultPolicy(policy => policy
            .WithOrigins(LogoutTestProgram.NavigationOrigin)
            .AllowAnyMethod()
            .AllowAnyHeader()));
        services.AddMvcCore().AddViews();
        schema.UseControllers(mvc => mvc.Conventions.Add(new ConsentAntiforgeryConvention()));
    }

    if (logout) {
        AddRepository<SchemataUser>();
        AddRepository<SchemataRole>();
        AddRepository<SchemataUserClaim>();
        AddRepository<SchemataRoleClaim>();
        AddRepository<SchemataUserLogin>();
        AddRepository<SchemataUserToken>();
        AddRepository<SchemataUserRole>();
        schema.UseIdentity();
        authorization.UseAuthorizationCodeFlow().UseNativeSingleSignOn().UseBackChannelLogout().UsePairwiseSubjects();
        authorization.UseIdentity<SchemataUser>();
        services.AddAuthentication(o => {
            o.DefaultAuthenticateScheme = IdentityConstants.ApplicationScheme;
            o.DefaultChallengeScheme = IdentityConstants.ApplicationScheme;
        });
    }
});

var app = builder.Build();
using (var scope = app.Services.CreateScope()) {
    var services = scope.ServiceProvider;
    var factory = services.GetRequiredService<IDbContextFactory<LogoutDbContext>>();
    await using var context = await factory.CreateDbContextAsync();
    await context.Database.EnsureCreatedAsync();
    var securities = services.GetRequiredService<ISecurityStore<SchemataSecurity>>();
    foreach (var usage in new[] { SecurityConstants.Usages.Signing, SecurityConstants.Usages.Encryption }) {
        using var rsa = RSA.Create(2048);
        await securities.CreateAsync(new() {
            Parent = SecurityParents.Issuer(issuer), Name = "issuer-" + usage, Kid = "issuer-" + usage,
            Kind = SecurityConstants.Kinds.PrivateKey, Usage = usage,
            Algorithm = SecurityConstants.Algorithms.Rsa, Value = rsa.ExportPkcs8PrivateKeyPem(),
            Status = SecurityConstants.Statuses.Valid,
        });
    }
    var applications = services.GetRequiredService<IApplicationManager<SchemataApplication>>();
    await applications.CreateAsync(new() {
        Name = "test-client", ClientId = "test-client", TokenEndpointAuthMethod = ClientAuthMethods.ClientSecretPost,
        Permissions = ["e:/Connect/Token"], GrantTypes = [GrantTypes.ClientCredentials],
    });
    if (navigation) {
        await applications.CreateAsync(new() {
            Name = "navigation-client", ClientId = "navigation-client", TokenEndpointAuthMethod = ClientAuthMethods.None,
            RedirectUris = [LogoutTestProgram.NavigationCallback],
            Permissions = ["e:/Connect/Authorize", "e:/Connect/Token"], GrantTypes = [GrantTypes.AuthorizationCode],
            ResponseTypes = [ResponseTypes.Code], Scope = Scopes.OpenId,
        });
    }

    if (logout) {
        var users = services.GetRequiredService<UserManager<SchemataUser>>();
        foreach (var name in new[] { "alice", "bob", "callback-only" }) {
            var created = await users.CreateAsync(new SchemataUser { Name = name, UserName = name });
            if (!created.Succeeded) {
                throw new InvalidOperationException($"Could not seed logout user {name}: {string.Join(", ", created.Errors.Select(error => error.Code))}");
            }
        }
    }
}

if (navigation) {
    app.MapGet(new Uri(issuer).AbsolutePath.TrimEnd('/') + "/interact", (HttpContext http, IAntiforgery antiforgery) =>
        Results.Text(antiforgery.GetAndStoreTokens(http).RequestToken));
}

if (logout) {
    app.MapPost("/test/login", async (HttpContext http, IOpSessionService sessions,
        SchemataUserManager<SchemataUser> users, SignInManager<SchemataUser> signIn) => {
        var form = await http.Request.ReadFormAsync();
        var subject = form["subject"].ToString();
        var sid = form["sid"].ToString();
        var user = await users.FindByCanonicalNameAsync(subject)
                ?? throw new InvalidOperationException($"Unknown logout fixture subject: {subject}.");
        var principal = await signIn.CreateUserPrincipalAsync(user);
        if (form["sidless"] != "true" && principal.Identity is ClaimsIdentity identity) {
            identity.AddClaim(new(Claims.SessionId, sid));
        }
        if (form["sidless"] == "true" && form["subject_only"] != "true") {
            var established = new ClaimsPrincipal(new ClaimsIdentity([new("sub", subject), new("sid", sid)], "host"));
            await sessions.IssueAsync(established, subject);
        }
        await http.SignInAsync(IdentityConstants.ApplicationScheme, principal);
        return Results.NoContent();
    });
    app.MapGet("/test/session", (HttpContext http) => Results.Json(new {
        Subject = http.User.FindFirstValue("sub"), SessionId = http.User.FindFirstValue("sid"),
    }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }));
}

app.Run();

namespace Schemata.Authorization.Foundation.Integration.Tests.Fixtures
{
    public partial class LogoutTestProgram
    {
        internal const string NavigationOrigin = "https://client.example";
        internal const string NavigationCallback = NavigationOrigin + "/callback";
    }

    internal sealed class ConsentAntiforgeryConvention : IApplicationModelConvention
    {
        public void Apply(ApplicationModel model) {
            foreach (var controller in model.Controllers.Where(c => c.ControllerType == typeof(ConnectController))) {
                foreach (var action in controller.Actions.Where(a => a.ActionName == nameof(ConnectController.ApproveInteraction))) {
                    action.Filters.Add(new ValidateAntiForgeryTokenAttribute());
                }
            }
        }
    }

    internal sealed class LogoutDbContext(DbContextOptions<LogoutDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) {
            model.Entity<SchemataApplication>();
            model.Entity<SchemataAuthorization>();
            model.Entity<SchemataScope>();
            model.Entity<SchemataSubjectMapping>();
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
