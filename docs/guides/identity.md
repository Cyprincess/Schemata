# Add Identity to the Student app

Add registration, login and token refresh to the app from [Getting Started](getting-started.md). Keep that app's web project settings and its Schemata JSON configuration. Add the following imports at the top of the indicated files and place the builder calls inside the existing `UseSchemata` callback.

## Add the package

`Schemata.Application.Complex.Targets` includes `Schemata.Identity.Foundation`. If you compose the app without that targets package, add the Identity package explicitly:

```shell
dotnet add package --prerelease Schemata.Identity.Foundation
```

## Enable sign-in and registration

In `Program.cs`, enable Identity with the default User and Role types and turn on registration. Add the host authentication and authorization middleware for protected account routes:

```csharp
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;

// Inside UseSchemata(schema => { ... }):
schema.UseAuthentication((AuthenticationBuilder _) => { });
var identity = schema.UseIdentity().UseRegistration();
```

Login, refresh and profile are part of `UseIdentity()`. Registration is opt-in. Enable account confirmation, password recovery, contact changes and authenticator setup as needed through the [Identity capabilities](../documents/identity.md#http-account-operations). Register a mail or SMS sender before enabling an operation you expect to send confirmation or recovery codes.

## Add Identity storage

Extend the `AppDbContext` from the previous guide with the default Identity entities:

```csharp
using Microsoft.EntityFrameworkCore;
using Schemata.Identity.Skeleton.Entities;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Student> Students => Set<Student>();
    public DbSet<SchemataUser> Users => Set<SchemataUser>();
    public DbSet<SchemataRole> Roles => Set<SchemataRole>();
    public DbSet<SchemataUserClaim> UserClaims => Set<SchemataUserClaim>();
    public DbSet<SchemataRoleClaim> RoleClaims => Set<SchemataRoleClaim>();
    public DbSet<SchemataUserRole> UserRoles => Set<SchemataUserRole>();
    public DbSet<SchemataUserLogin> UserLogins => Set<SchemataUserLogin>();
    public DbSet<SchemataUserToken> UserTokens => Set<SchemataUserToken>();
}
```

A regular `DbContext` keeps the User and Role GUID primary keys separate from the canonical-name references in the relationship tables. The Identity feature registers the stores; you supply their repositories. Before testing with the expanded model, switch the tutorial's SQLite connection string to a new database file. `EnsureCreatedAsync()` creates the schema for an empty database, not a migration for an existing one.

## Supply resource names and repositories

Give User and Role resources an application-owned naming policy. The advisor below supplies the short `Name`; the existing repository advisor then derives the canonical name. This example uses a generated suffix so the durable name does not depend on the username or display name.

Create `AdviceAddIdentityName.cs`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;

public sealed class AdviceAddIdentityName<TEntity> : IRepositoryAddAdvisor<TEntity>
    where TEntity : class, ICanonicalName
{
    public int Order => 0;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext context,
        IRepository<TEntity> repository,
        TEntity entity,
        MutationOptions options,
        CancellationToken ct)
    {
        entity.Name ??= $"account-{Guid.NewGuid():N}";
        return Task.FromResult(AdviseResult.Continue);
    }
}
```

In `Program.cs`, add the following to the service configuration. Keep the existing Student repository and the `UseEntityFrameworkCore<AppDbContext>()` call that configures SQLite:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository.Advisors;
using Schemata.Identity.Skeleton.Entities;

// Inside UseSchemata(schema => { ... }):
schema.ConfigureServices(services => {
    services.AddRepository<SchemataUser, EfCoreRepository<AppDbContext, SchemataUser>>();
    services.AddRepository<SchemataRole, EfCoreRepository<AppDbContext, SchemataRole>>();
    services.AddRepository<SchemataUserClaim, EfCoreRepository<AppDbContext, SchemataUserClaim>>();
    services.AddRepository<SchemataRoleClaim, EfCoreRepository<AppDbContext, SchemataRoleClaim>>();
    services.AddRepository<SchemataUserRole, EfCoreRepository<AppDbContext, SchemataUserRole>>();
    services.AddRepository<SchemataUserLogin, EfCoreRepository<AppDbContext, SchemataUserLogin>>();
    services.AddRepository<SchemataUserToken, EfCoreRepository<AppDbContext, SchemataUserToken>>();

    services.TryAddEnumerable(ServiceDescriptor.Scoped<
        IRepositoryAddAdvisor<SchemataUser>, AdviceAddIdentityName<SchemataUser>>());
    services.TryAddEnumerable(ServiceDescriptor.Scoped<
        IRepositoryAddAdvisor<SchemataRole>, AdviceAddIdentityName<SchemataRole>>());
});
```

## Optional: let users sign in with a contact key

To allow a username, email or phone key, select Enabled alias mode on the builder before running the app:

```csharp
using Schemata.Identity.Skeleton.Services;

// After the UseIdentity call, inside the same UseSchemata callback:
identity.UseUserNameAliases(UserNameAliasMode.Enabled);
```

With a username present it wins. Without one, supply exactly one of `email_address` and `phone_number`. For phone input, use `+14155550123` or split it into `phone_region: "+1"` and `phone_number: "4155550123"`. The alias selects a lookup key; it does not change confirmation, password, lockout or two-factor checks. See [alias selection and write ownership](../documents/identity.md#alias-selection-and-write-ownership) for Explicit mode and [username normalization](../documents/identity.md#username-normalization) for accepted username forms and phone normalization limits.

## Optional: provision identities from a directory

Install `Schemata.Identity.Scim` and enable its User and Group adapter on the same Identity builder:

```shell
dotnet add package --prerelease Schemata.Identity.Scim
```

```csharp
using Microsoft.AspNetCore.Builder;

// After the UseIdentity call, inside the same UseSchemata callback:
identity.UseScim(scim => scim.WithAuthentication().WithAuthorization());
```

Before exposing the SCIM endpoints, configure a provisioning authentication scheme, a write policy and an `IScimProvisioningDomainProvider` for your directory. Add the `ScimProvisioningBinding` entity and repository alongside Identity's existing storage in `AppDbContext`. `UseScim()` is separate from `/Authenticate/Register`: SCIM administrator operations neither accept a User password nor issue sign-in credentials. Follow the [SCIM provisioning setup and scenarios](../documents/scim.md) to wire these host dependencies and reconcile users and memberships.

## Verify

Start the app and use the HTTP address printed on startup. The commands below use `http://localhost:5000`; change the address if your launch profile uses a different port.

```shell
dotnet run
```

In a separate shell, register a local test account, then sign in with the same `username` and password:

```shell
curl -fS http://localhost:5000/Authenticate/Register \
     -H 'Content-Type: application/json' \
     -d '{"username":"alice","email_address":"alice@example.com","password":"Valid-Pass123!"}'

curl -fS http://localhost:5000/Authenticate/Login \
     -H 'Content-Type: application/json' \
     -d '{"username":"alice","password":"Valid-Pass123!"}'
```

With default sign-in options, registration can also issue a token pair. Use `access_token` and `refresh_token` from the login response in the next requests. Replace the two example shell values with the actual tokens. `/Account/Profile` is protected by Identity, whether or not you have enabled authorization on Student routes.

```shell
ACCESS_TOKEN='paste-access-token-here'
REFRESH_TOKEN='paste-refresh-token-here'

curl -fS http://localhost:5000/Account/Profile \
     -H "Authorization: Bearer $ACCESS_TOKEN"

curl -fS http://localhost:5000/Authenticate/Refresh \
     -H 'Content-Type: application/json' \
     -d "{\"refresh_token\":\"$REFRESH_TOKEN\"}"
```

A successful refresh returns another bearer token pair. Treat both tokens as credentials. The Identity bearer API is separate from the OAuth and OpenID Connect server.

## Next steps

- [Access Control](access-control.md) adds permission checks to application operations.
- [Authorization](authorization.md) adds an OAuth and OpenID Connect server.

## See also

- [Identity reference](../documents/identity.md) describes store behavior, account lifecycle and endpoint capabilities.
- [SCIM surface matrix](../documents/scim-surface-matrix.md) lists the directory provisioning routes and their supported operations.
