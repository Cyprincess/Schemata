# Unit of work

Commit a batch of Student writes together. Use the Student application from [Getting Started](getting-started.md), with its EF Core repository and application-owned name advisor.

## Register a scoped unit of work

In `Program.cs`, append `.WithUnitOfWork<AppDbContext>()` to the existing repository registration. Keep the Student name advisor registration:

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository.Advisors;

schema.ConfigureServices(services => {
    services.AddRepository<Student, EfCoreRepository<AppDbContext, Student>>()
        .UseEntityFrameworkCore<AppDbContext>(
            (_, options) => options.UseSqlite("Data Source=app.db"))
        .WithUnitOfWork<AppDbContext>();

    services.TryAddEnumerable(
        ServiceDescriptor.Scoped<IRepositoryAddAdvisor<Student>, AdviceAddStudentName>());
    services.AddTransient<EnrollmentService>();
});
```

`WithUnitOfWork` makes the typed unit injectable. A repository can also create a caller-owned unit with `Begin()` or open an implicit one when it stages a standalone write, without this registration.

## Enlist and commit

Add `EnrollmentService.cs`. Resolve this service once per operation scope: the injected unit of work is one-shot.

```csharp
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Entity.Repository;

public sealed class EnrollmentService(
    IRepository<Student> students,
    IUnitOfWork<AppDbContext> unit)
{
    public async Task EnrollBatchAsync(IEnumerable<string> names, CancellationToken ct = default)
    {
        students.Join(unit);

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

Join every participating repository to the same unit before using it. They must share a compatible provider, context type and source binding. After `Join`, call `unit.CommitAsync()`, not the repository's `CommitAsync()`. An `Applied` result means this call staged a write; it still needs a successful commit. If staging fails and the scope ends without a commit, disposal attempts rollback.

## Choose ownership for the next operation

For an explicit transaction without injection, use `await using var unit = students.Begin()` and commit through `unit`. Both `Begin` and `Join` leave the repository enlisted; use a fresh repository for work after completion. The scoped unit also requires a new scope for its next transaction.

For a standalone write, omit `Begin` and `Join`, stage the write, and call `students.CommitAsync()`. If the call succeeds, the repository reopens for reads and starts a fresh implicit unit on its next write. A thrown commit does not mean the database rolled back. Inspect [completion evidence](../documents/repository/unit-of-work.md#iunitofwork-interface) before considering a retry.

## Verify

From a request or service scope, call `EnrollBatchAsync` with two names, then check that both rows are visible from a fresh scope. In a separate scope, stage a new student and call the unit's `RollbackAsync` instead of committing; a fresh repository should not find that row. Read and write through fresh repositories after each caller-owned unit completes.

## Next steps

- [Object mapping](object-mapping.md): give the Student API separate request and response DTOs.
- [Query caching](query-caching.md): cache scalar reads and invalidate them after commit.

## See also

- [Unit of work reference](../documents/repository/unit-of-work.md)
- [Mutation pipeline](../documents/repository/mutation-pipeline.md)
