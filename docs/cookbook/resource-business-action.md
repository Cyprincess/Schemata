# Publish a resource with a business action

## What you'll build

Add an instance-scoped `publish` method that changes one Course from `draft` to `published`. The handler owns the transition and commit; Resource supplies routing, policy, request replay, and a freshness check. [AIP-136](https://google.aip.dev/136) calls for a POST binding with a colon-delimited verb for a mutating custom method.

## Prerequisites

- The registered `Course` resource, mappings, name advisor, and SQLite repository from [Add a resource](adding-a-resource.md).
- The Identity bearer and Security setup from [Access control](../guides/access-control.md), or an equivalent authenticated host. Use the Identity bearer scheme in the setup below, or substitute your installed scheme.
- `Schemata.Caching.Memory` for request replay in this single-process sample. The C# and wire examples were traced against source, not executed.

## Step 1: Add the publication state and version

On the existing `Course` entity, add `IConcurrency` to its interface list, keep its `ICanonicalName` and other traits, and add the method attribute beside `[Resource]`. Add the following fields inside `Course`:

```csharp
[ConcurrencyCheck]
public Guid Timestamp { get; set; }

public CoursePublicationState State { get; set; } = CoursePublicationState.Draft;
```

Import `System.ComponentModel.DataAnnotations` for `ConcurrencyCheck`. Start with a fresh sample database initialized with the current `Course` model. Keep publication state off `CourseRequest`.
Add `public CoursePublicationState State { get; set; }` to `CourseDetail` and `CourseSummary`.

Add `IFreshness` and `IConcurrency` to `CourseDetail` and add these fields. The standard Course mapping must carry `Timestamp` from the entity so that `DefaultEntityTagProvider` can populate `EntityTag` on a Get response. The serializers hide `Timestamp` through `[JsonIgnore]` while exposing the string tag as `etag`.

```csharp
public string? EntityTag { get; set; }

[JsonIgnore]
public Guid Timestamp { get; set; }
```

`IFreshness`, `IConcurrency`, and `JsonIgnore` use the imports shown below. Put the enum and command in the same namespace as the resource:

```csharp
using System.Security.Claims;
using System.Text.Json.Serialization;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch;

public enum CoursePublicationState
{
    StateUnspecified,
    Draft,
    Published,
}

public sealed class PublishCourseRequest : ICommand<CourseDetail>, ICanonicalName, IFreshness,
    IRequestIdentification, IRequestPrincipal
{
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
    public string? EntityTag { get; set; }
    public string? RequestId { get; set; }

    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }
}
```

Add `[ResourceMethod("publish", typeof(PublishCourseHandler), ResourceMethodScope.Instance)]` to `Course` using `Schemata.Abstractions.Resource`. The attribute registers its `IRequestHandler<PublishCourseRequest, CourseDetail>` implementation when the resource is registered. The method DTO implements `IRequestPrincipal` so the Resource dispatcher can pass the authenticated caller to the inner handler. `IFreshness` and `IRequestIdentification` supply optional `etag` and `request_id` inputs.

## Step 2: Implement the transition and check the write result

The Resource method pipeline checks the target and loads the row for instance authorization and freshness before sending the inner command. The handler receives the command, not that loaded row, and performs its own read for the transition. On HTTP the route supplies `CanonicalName`; on gRPC the request's `name` field supplies it.

```csharp
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Common.Errors;
using Schemata.Entity.Repository;
using Schemata.Dispatch;

public sealed class PublishCourseHandler(IRepository<Course> courses, IResourceMutation<Course> mutation)
    : IRequestHandler<PublishCourseRequest, CourseDetail>
{
    public async Task<CourseDetail> HandleAsync(
        PublishCourseRequest request, AdviceContext context, CancellationToken ct = default)
    {
        var course = await courses.SingleOrDefaultAsync(
            query => query.Where(candidate => candidate.CanonicalName == request.CanonicalName), ct);

        if (course is null)
            throw SchemataResourceErrors.NotFound<Course>(request.CanonicalName);

        if (course.State != CoursePublicationState.Draft)
            throw SchemataResourceErrors.InvalidTransition<Course>(
                course.CanonicalName, subject: "state",
                description: "Only draft courses can be published.", reason: "COURSE_NOT_DRAFT");

        course.State = CoursePublicationState.Published;
        var outcome = await mutation.UpdateAsync(course, null, Operations.Update, ct);
        if (outcome != MutationResult.Applied)
            throw SchemataResourceErrors.PreconditionFailed<Course>(
                course.CanonicalName, subject: "state",
                description: "The publication update was not applied.", reason: "COURSE_NOT_PUBLISHED");

        return new CourseDetail {
            Name = course.Name,
            CanonicalName = course.CanonicalName,
            Title = course.Title,
            Credits = course.Credits,
            CreateTime = course.CreateTime,
            UpdateTime = course.UpdateTime,
            State = course.State,
        };
    }
}
```

With no caller-owned transaction, `IResourceMutation<Course>` commits its own unit of work. Check its return value before reporting the new state; an advisor can stop the write without throwing. A state rejection returns HTTP 400 or gRPC `FAILED_PRECONDITION` with `COURSE_NOT_DRAFT`. A vetoed write still returns HTTP 412 or gRPC `FAILED_PRECONDITION` with `COURSE_NOT_PUBLISHED`. This handler leaves the response concurrency stamp empty, so clients should Get the course again when they need its new ETag. See [AIP business logic](../documents/resource/aip-business-logic.md#requirement-matrix) for the distinction between transition rules and their transport errors.

## Step 3: Activate policy and replay

Keep the Course repository, Mapster mappings, and both transports from the preceding recipe. Replace its Resource registration with the following in `Program.cs`:

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

// Inside UseSchemata, keeping UseIdentity(), mappings, and repositories:
schema.UseSecurity();
schema.ConfigureServices(services => services.AddMemoryCacheProvider());
schema.UseResource()
      .WithAuthentication(IdentityConstants.BearerScheme)
      .WithAuthorization()
      .MapHttp()
      .MapGrpc()
      .AddResource<Course>();
```

Grant `course.publish` to callers allowed to publish. The default providers match the configured permission claims from the authenticated principal. For row-specific rules, register an `IAccessProvider<Course, PublishCourseRequest>` or an `IEntitlementProvider<Course, PublishCourseRequest>` as appropriate. A finalized replay runs the earlier authentication and coarse permission wraps, but returns before instance loading and the business handler. See [resource idempotency](../documents/resource/create-pipeline.md#idempotency) for the replay boundary.

## Step 4: Verify the HTTP and gRPC calls

Create a draft Course as a caller allowed to create and read it. Use the `name` returned by Create to extract the leaf ID, and Get that Course to obtain its `etag`. Use both in the POST below with an authorized bearer token. The body contains only action options; the route selects the target.

```http
POST /v1/courses/course-42:publish
Authorization: Bearer <access-token>
Content-Type: application/json

{
  "etag": "W/\"example-tag-from-get\"",
  "request_id": "d6bd02c6-88f1-4740-a11c-70a92667781b"
}
```

Expect a bare Course detail with `name: "courses/course-42"` and `state: "published"`. Reload and confirm the new state. An exact completed retry with the same ID and payload replays that result. On a new request ID, omit the ETag to check the transition error; a stale ETag can fail before the handler reaches that check.

On gRPC, call unary `PublishCourse` on the reflected `CourseService`. Use the full canonical `name`, such as `courses/course-42`, with `etag` and `request_id` on `PublishCourseRequest`. The method returns `CourseDetail`; read the state as a protobuf enum. Look up the service's package in reflection if the CLR entity is namespaced.

## Common pitfalls

- **Treating the early ETag check as an atomic condition on the write.** The method advisor checks one load; the handler reads again. The provider's conditional write protects the version read by the handler. If the client's version must be a single atomic condition on the transition, carry that version to the conditional write.
- **Rotating the concurrency token in an update advisor.** EF Core uses the handler's stamp as the original value and replaces a configured GUID token when saving. Preserve it for the provider's comparison.
- **Checking only `UseSecurity()`.** Activate the Resource stages with the builder extensions and install the matching auth scheme. The provider registrations alone do not protect Resource routes.
- **Assuming that every error releases a request ID.** A failure after inner dispatch reaches business execution can leave the reservation pending. See [custom methods](../documents/resource/custom-methods.md) for replay and settlement boundaries.

## See also

- [Custom methods](../documents/resource/custom-methods.md)
- [AIP business logic](../documents/resource/aip-business-logic.md)
- [Security](../documents/security.md)
