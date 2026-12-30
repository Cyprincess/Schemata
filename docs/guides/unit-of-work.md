# Unit of work

Commit a batch of Student writes together. Use the Student application from [Getting Started](getting-started.md), with its EF Core repository and application-owned name advisor.

## Enlist and commit

Keep the existing Student repository and name advisor registrations. Add `services.AddTransient<EnrollmentService>();` to their `ConfigureServices` callback in `Program.cs`.

Add `EnrollmentService.cs` and resolve it from a fresh operation scope for each batch:

```csharp
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Entity.Repository;

public sealed class EnrollmentService(IRepository<Student> students)
{
    public async Task EnrollBatchAsync(IEnumerable<string> names, CancellationToken ct = default)
    {
        await using var unit = students.Begin();

        foreach (var name in names)
        {
            var student = new Student { FullName = name, Age = 18 };
            if (await students.AddAsync(student, ct) == MutationResult.NoWrite)
                throw new InvalidOperationException("Student enrollment did not stage a write.");
        }

        await unit.CommitAsync(ct);
    }
}
```

`Begin()` enlists the Student repository and returns a unit owned by the caller. To write through another repository in the same transaction, call its `Join(unit)` before staging changes. Both repositories must use a compatible provider, context type and source binding. Use separate units for separate sources; this API does not coordinate distributed transactions.

Commit through `unit.CommitAsync()`. `Applied` means the write was staged, so it is not yet durable. If staging fails, disposing the unfinished unit attempts rollback. After the caller-owned unit completes, use fresh repositories for the next operation.

## Choose ownership for the next operation

For a standalone write, omit `Begin` and `Join`, stage the write, and call `students.CommitAsync()`. If the call succeeds, the repository reopens for reads and starts a fresh implicit unit on its next write. A thrown commit does not mean the database rolled back. Inspect [completion evidence](../documents/repository/unit-of-work.md#iunitofwork-interface) before considering a retry.

## Verify

From a request or service scope, call `EnrollBatchAsync` with two names, then check that both rows are visible from a fresh scope. In a separate scope, stage a new student and call the unit's `RollbackAsync` instead of committing; a fresh repository should not find that row. Read and write through fresh repositories after each caller-owned unit completes.

## Next steps

- [Object mapping](object-mapping.md): give the Student API separate request and response DTOs.
- [Query caching](query-caching.md): cache scalar reads and invalidate them after commit.

## See also

- [Unit of work reference](../documents/repository/unit-of-work.md)
- [Mutation pipeline](../documents/repository/mutation-pipeline.md)
