# Custom advisor

## What you'll build

Add a repository update advisor that trims a student's `FullName` before validation and storage. Verify the persisted value with a separate HTTP read. The resource's `Name` and `CanonicalName` stay unchanged.

## Prerequisites

- The Student API from [Getting started](../guides/getting-started.md), including its EF Core repository and SQLite database.
- A student created through that API. Keep its `name` from the create response for the verification requests.

## Step 1: Implement the update advisor

Add `TrimStudentFullName.cs` next to `Student.cs` in the same namespace. `IRepositoryUpdateAdvisor<Student>` takes the repository, entity, and current call's `MutationOptions` after the explicit `AdviceContext`.

```csharp
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;

public sealed class TrimStudentFullName : IRepositoryUpdateAdvisor<Student>
{
    public int Order => AdviceUpdateTimestamp.DefaultOrder - 1;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext ctx,
        IRepository<Student> repository,
        Student entity,
        MutationOptions options,
        CancellationToken ct = default)
    {
        entity.FullName = entity.FullName?.Trim();
        return Task.FromResult(AdviseResult.Continue);
    }
}
```

The advisor runs before the built-in update timestamp and update validation advisors. Returning `Continue` lets those stages run and lets the repository stage the write.

## Step 2: Register it with the repository

Inside the guide's existing `schema.ConfigureServices(services => { ... })` block, add this registration. Keep the existing repository and create-advisor registrations.

```csharp
services.TryAddEnumerable(
    ServiceDescriptor.Scoped<IRepositoryUpdateAdvisor<Student>, TrimStudentFullName>());
```

The code uses `Microsoft.Extensions.DependencyInjection`, `Microsoft.Extensions.DependencyInjection.Extensions`, and `Schemata.Entity.Repository.Advisors`. `TryAddEnumerable` keeps other update advisors and avoids adding the same service and implementation pair twice.

## Step 3: Verify the stored update

Restart the app. Set `STUDENT_NAME` to the existing student's full resource name (including `students/`) and adjust the base URL to the port printed by the app. Send a PATCH, then read the resource in a separate request:

```shell
curl -X PATCH "http://localhost:5000/v1/$STUDENT_NAME" \
     -H 'Content-Type: application/json' \
     -d '{"full_name":"  Alice Example  ","age":20}'
curl "http://localhost:5000/v1/$STUDENT_NAME"
```

Check that the GET response contains `"full_name":"Alice Example"` and the same resource `name`. The separate read checks what was persisted rather than the updated entity in memory.

## Common pitfalls

- Register the implementation under `IRepositoryUpdateAdvisor<Student>`. Registering it only by its concrete type does not put it in the chain.
- Keep identity fields separate from display fields. Trim `FullName`, not `Name` or `CanonicalName`.
- Use `Continue` for an in-memory transformation. `Handle` stops the chain and skips the provider's normal staging; changing a property alone is not a replacement write.
- Direct EF Core updates bypass the repository advisor. Use `IRepository<Student>.UpdateAsync` or an operation that calls it.

## See also

- [Advice runtime](../documents/advice/runtime.md)
- [Mutation pipeline](../documents/repository/mutation-pipeline.md)
- [Update pipeline](../documents/resource/update-pipeline.md)
