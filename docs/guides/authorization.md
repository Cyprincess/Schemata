# Authorization

Add an OAuth 2.0 authorization server to the Student app from [Getting Started](getting-started.md).
Use the client-credentials grant to obtain an access token and call the Student resource.

## Add the packages

`Schemata.Application.Complex.Targets` includes Authorization Foundation. If you compose packages
individually, add `Schemata.Authorization.Foundation` and the cache provider you use. The
example uses `Schemata.Caching.Memory` for local development.

## Enable the token endpoint

Add these calls inside the existing `UseSchemata` block in `Program.cs`:

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Authorization.Skeleton;

schema.Services.AddMemoryCacheProvider();
schema.UseSecurity();
schema.UseAuthorization(options => {
    options.Issuer = "https://localhost:5001";
    options.AccessTokenFormat = AuthorizationConstants.TokenFormats.Jwt;
}).UseClientCredentialsFlow();
```

Install one security feature. Authorization reads the security and token types during service
configuration, so the two builder calls can appear in either order. This example chooses a signed
JWT so the server needs only a signing key; the default `Jwe` format also needs an encryption key.
Keep the issuer identical to the HTTPS base URL the client uses. A client-credentials-only setup
serves OAuth metadata at `/.well-known/oauth-authorization-server` (or appends the issuer path
when the issuer has one); OIDC discovery is mapped at `{issuerPath}/.well-known/openid-configuration`
when the authorize endpoint is installed. See [Authorization endpoints](../documents/authorization.md#endpoints)
for discovery and issuer configuration.

## Register storage and protect the Student endpoint

Add the entity sets to the existing `AppDbContext` and their repositories to the existing
`schema.ConfigureServices` callback. Reuse its EF Core connection and `AppDbContext` factory.

```csharp
using Microsoft.EntityFrameworkCore;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Security.Skeleton.Entities;

// Inside AppDbContext:
public DbSet<SchemataApplication> Applications => Set<SchemataApplication>();
public DbSet<SchemataAuthorization> Authorizations => Set<SchemataAuthorization>();
public DbSet<SchemataScope> Scopes => Set<SchemataScope>();
public DbSet<SchemataSecurity> Securities => Set<SchemataSecurity>();
public DbSet<SchemataToken> Tokens => Set<SchemataToken>();
```

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository.Advisors;
using Schemata.Security.Skeleton.Entities;

// Inside schema.ConfigureServices(services => { ... }):
services.AddRepository<SchemataApplication, EfCoreRepository<AppDbContext, SchemataApplication>>();
services.AddRepository<SchemataAuthorization, EfCoreRepository<AppDbContext, SchemataAuthorization>>();
services.AddRepository<SchemataScope, EfCoreRepository<AppDbContext, SchemataScope>>();
services.AddRepository<SchemataSecurity, EfCoreRepository<AppDbContext, SchemataSecurity>>();
services.AddRepository<SchemataToken, EfCoreRepository<AppDbContext, SchemataToken>>();
services.TryAddEnumerable(
    ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataToken>, AdviceAddResourceName<SchemataToken>>());
```

`AdviceAddResourceName<TEntity>` below supplies the name of rows created during issuance. Seed rows
carry explicit names. The canonical-name advisor derives the full resource name after this advisor.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;

public sealed class AdviceAddResourceName<TEntity> : IRepositoryAddAdvisor<TEntity>
    where TEntity : class
{
    public int Order => 0;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext context, IRepository<TEntity> repository, TEntity entity,
        MutationOptions options, CancellationToken ct = default)
    {
        if (entity is ICanonicalName named && string.IsNullOrWhiteSpace(named.Name))
            named.Name = $"resource-{Guid.NewGuid():n}";

        return Task.FromResult(AdviseResult.Continue);
    }
}
```

Add authentication to the existing Student registration. This checks the caller's access token;
attach your own authorization policy before deploying it.

```csharp
using Microsoft.AspNetCore.Builder;
using Schemata.Authorization.Foundation.Authentication;

schema.UseResource()
      .MapHttp()
      .Use<Student>()
      .WithAuthentication(SchemataAuthorizationSchemes.Bearer);
```

Use a fresh development database so `EnsureCreatedAsync()` creates all the tables before seeding.

## Seed an issuer key and a confidential client

Run this inside the existing startup service scope, after creating the schema and
before `app.Run()`. The sample secret is for local development only.

```csharp
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;

const string issuer = "https://localhost:5001";
var services = scope.ServiceProvider;
var applications = services.GetRequiredService<IApplicationManager<SchemataApplication>>();
var securities = services.GetRequiredService<ISecurityStore<SchemataSecurity>>();
var verifier = services.GetRequiredService<ISecretVerifier>();

var hasSigningKey = false;
await foreach (var _ in securities.ListByParentAsync(
                   issuer, SecurityConstants.Kinds.PrivateKey,
                   SecurityConstants.Usages.Signing, SecurityConstants.Statuses.Valid))
{
    hasSigningKey = true;
    break;
}

if (!hasSigningKey)
{
    using var rsa = RSA.Create(2048);
    await securities.CreateAsync(new SchemataSecurity {
        Parent = issuer,
        Name = "issuer-signing",
        Kind = SecurityConstants.Kinds.PrivateKey,
        Usage = SecurityConstants.Usages.Signing,
        Algorithm = SecurityConstants.Algorithms.Rsa,
        Kid = "student-signing-1",
        Value = rsa.ExportPkcs8PrivateKeyPem(),
        Status = SecurityConstants.Statuses.Valid,
    });
}

if (await applications.FindByClientIdAsync("student-app") is null)
{
    var client = new SchemataApplication {
        Name = "student-app",
        ClientId = "student-app",
        ClientName = "Student App",
        TokenEndpointAuthMethod = AuthorizationConstants.ClientAuthMethods.ClientSecretBasic,
        GrantTypes = [AuthorizationConstants.GrantTypes.ClientCredentials],
        Permissions = ["e:/Connect/Token"],
    };
    await applications.CreateAsync(client);

    await securities.CreateAsync(new SchemataSecurity {
        Parent = SecurityParents.Application(client),
        Name = "student-client-password",
        Key = "student-app",
        Kind = SecurityConstants.Kinds.Password,
        Usage = SecurityConstants.Usages.Authentication,
        Algorithm = SecurityConstants.Algorithms.Pbkdf2,
        Value = await verifier.HashAsync("development-only-secret"),
        Status = SecurityConstants.Statuses.Valid,
    });
}
```

`ClientId` identifies the protocol client. Its separate `Name` becomes the leaf of the canonical
application reference used by the credential and token rows. The key row uses the storage
algorithm `rsa`, which Authorization maps to the JOSE signing algorithm `RS256`. See
[Security key rotation](../documents/security.md#key-rotation) for operating issuer keys.

## Verify

Start the app on `https://localhost:5001` with a development certificate trusted by your HTTP
client. Send one client authentication method: the registered HTTP Basic credential.

```bash
curl --user student-app:development-only-secret \
     --data-urlencode 'grant_type=client_credentials' \
     https://localhost:5001/Connect/Token
```

Use the returned `access_token` as a Bearer token. This grant returns neither an ID token nor a
refresh token. The access-token audience defaults to the issuer in this configuration.

```bash
curl --header 'Authorization: Bearer <access_token>' https://localhost:5001/v1/students
```

## Next steps

- [Set up an OIDC server](../cookbook/oidc-server.md) for user sign-in and authorization code with PKCE.
- [Configure the gRPC transport](grpc-transport.md) to protect separately registered gRPC resources.

## See also

- [Authorization reference](../documents/authorization.md) for endpoint activation, step-up
  authentication and historical grants.
- [SCIM Applications](../documents/scim.md#authorization-applications) for external provisioning.
