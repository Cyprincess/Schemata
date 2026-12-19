# Add access control to the Student API

Require an Identity bearer token and permission claims on Student operations, then limit Student lists to the caller's rows. Start with [Identity](identity.md) for account registration and login. Keep the Student resource and DTOs you already registered; [Object Mapping](object-mapping.md) shows how to use separate DTOs.

## Add the package

`Schemata.Application.Complex.Targets` includes `Schemata.Security.Foundation`. If your project uses individual packages and does not already reference Security Foundation, add it:

```shell
dotnet add package --prerelease Schemata.Security.Foundation
```

## Activate the Resource checks

In `Program.cs`, add `UseSecurity()` and replace the existing Student resource builder chain in `UseSchemata`:

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Identity;

// Inside UseSchemata, alongside the existing UseIdentity() registration:
schema.UseSecurity();
schema.UseResource()
      .WithAuthentication(IdentityConstants.BearerScheme)
      .WithAuthorization()
      .MapHttp()
      .Use<Student, StudentRequest, StudentDetail, StudentSummary>();
```

Use `.Use<Student>()` if you have kept the entity as the only role. `UseSecurity()` supplies the default services. `WithAuthentication()` activates the authentication wrap and selects the Identity bearer scheme for the Resource endpoint. `WithAuthorization()` activates the coarse check and the Resource access and entitlement stages. `[Anonymous]` operations bypass the authentication and access checks, but still use registered entitlement filters.

## Grant operation permissions

The default resolver uses the kebab-case CLR entity type and operation. The default matcher reads `role` claims. Grant `student.list` to list, `student.create` to create, and `student.get`, `student.update`, or `student.delete` for the other verbs. The claim `student.*` grants every Student operation; `*.list` matches List for a two-segment permission. A bare `*` does not match these permissions.

For a local test account, grant `student.*` in trusted code after Alice has registered, then sign in again to get a token containing the new claim. Never expose this grant on a public registration route:

```csharp
using System;
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Identity.Skeleton.Entities;

// In an administrator-controlled service scope:
var users = scope.ServiceProvider.GetRequiredService<UserManager<SchemataUser>>();
var alice = await users.FindByEmailAsync("alice@example.com")
    ?? throw new InvalidOperationException("Register Alice before granting permissions.");
var result = await users.AddClaimAsync(alice, new Claim("role", "student.*"));
if (!result.Succeeded)
    throw new InvalidOperationException("The Student permission was not granted.");
```

## Limit list visibility

Add `IOwnable` and populate `Owner` as described in [Ownership and row ACL](../cookbook/ownership-and-row-acl.md). Use the caller's canonical subject as the value, not the username or UID. Use a fresh sample database initialized with the current `Student` model.

A Resource List entitlement provider receives `ListRequest` as its payload type argument. Register this provider if the List operation needs its own row filter in addition to the repository policy, or use it with another trusted mechanism that stamps `Owner` at insert:

```csharp
using System;
using System.Linq.Expressions;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Resource;
using Schemata.Security.Skeleton;
using static Schemata.Abstractions.SchemataConstants;

public sealed class StudentListEntitlement : IEntitlementProvider<Student, ListRequest>
{
    public Task<Expression<Func<Student, bool>>?> GenerateEntitlementExpressionAsync(
        AccessContext<ListRequest> context,
        ClaimsPrincipal? principal,
        CancellationToken ct = default)
    {
        var subject = principal?.FindFirstValue(IdentityClaims.Subject);
        Expression<Func<Student, bool>> filter = string.IsNullOrEmpty(subject)
            ? student => false
            : student => student.Owner == subject;
        return Task.FromResult<Expression<Func<Student, bool>>?>(filter);
    }
}
```

```csharp
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Resource;
using Schemata.Security.Skeleton;

// Inside UseSchemata:
schema.ConfigureServices(services =>
    services.AddScoped<IEntitlementProvider<Student, ListRequest>, StudentListEntitlement>());
```

The default entitlement provider returns `null` for uncustomized payloads. A List-only entitlement does not protect Get, Update, Delete, or custom methods. Use repository ownership or provide the corresponding operation policies when those operations must protect the same rows. See [Security](../documents/security.md#extension-points) for choosing `IAccessProvider` instead of a row predicate.

## Verify

Start the app and use [the Identity login request](identity.md) to obtain a fresh token. Replace the example token before running the requests. The commands and responses below describe expected behavior; the integration was traced in source, not executed.

```shell
ACCESS_TOKEN='paste-alices-access-token-here'

curl -i http://localhost:5000/v1/students
curl -i http://localhost:5000/v1/students \
     -H "Authorization: Bearer $ACCESS_TOKEN"
```

Expect 401 without a token, 403 with a valid token lacking `student.list`, and a list of Alice's rows with the granted permission. Create a row as a second permitted test user, then repeat as Alice to distinguish an actual row filter from a list that happens to be empty.

## Next steps

- [Apply repository ownership](../cookbook/ownership-and-row-acl.md) to protect more than the List operation.
- [Expose a gRPC adapter](grpc-transport.md) and exercise authentication and permissions there too.

## See also

- [Security](../documents/security.md)
- [Repository ownership](../documents/repository/ownership.md)
- [Resource authorization requirements](../documents/resource/aip-business-logic.md#requirement-matrix)
