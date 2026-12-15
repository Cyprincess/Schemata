# Soft delete and recovery

## What you'll build

Delete a student without removing its row, restore it through the API, and query tombstones from application code.

## Prerequisites

- Complete [Getting Started](../guides/getting-started.md). Its `Student` implements `ISoftDelete`, and its HTTP resource registration enables the default operations.
- Create a disposable student. Set `student_url` to the student instance URL, and `students_url` to the collection URL.

## Step 1: Delete the student

```shell
curl -i -X DELETE "$student_url"
```

The normal soft-delete response includes the tombstoned detail, including `delete_time` if the detail contract exposes it. The repository modifies `DeleteTime` through a nested update; the remove advisor handles the request without issuing a physical delete. The update still needs to stage and commit successfully.

## Step 2: Verify tombstone visibility

```shell
curl "$students_url"
curl "$students_url?show_deleted=true"
curl "$student_url"
```

Regular List excludes the student. `show_deleted=true` includes both live and deleted students. Get by name can still return the tombstone. The repository's default query filter applies unless a caller, including a resource handler, explicitly bypasses it.

## Step 3: Restore the student

```shell
curl -X POST "${student_url}:undelete" \
     -H 'Content-Type: application/json' -d '{}'
curl "$students_url"
```

The restore clears `DeleteTime` and `PurgeTime` through the update path. Verify that the student is back in the regular list. Trying to undelete a live student returns a conflict. For permanent removal, first delete the student again, then POST `{}` to `${student_url}:expunge`. A subsequent Get should return not found. The built-in expunge handler rejects a live student.

## Step 4: List tombstones in application code

To return only deleted students, bypass the automatic filter and apply the opposite predicate. The fragment assumes a resolved `IRepository<Student>` named `repository` and a cancellation token `ct`:

```csharp
using System.Linq;
using Schemata.Entity.Repository;

var tombstones = await repository.ListAsync<Student>(
    query => query.Where(student => student.DeleteTime != null), ct,
    new QueryOptions(IgnoreSoftDelete: true)).ToListAsync(ct);
```

Verify that every returned row has a non-null `DeleteTime`. The option applies to this query only.

## Common pitfalls

- `PurgeTime` stores a policy value. Set the retention policy and implement its enforcement in the application; setting the field does not schedule a job.
- `:purge` is a separate, scheduler-backed collection operation. Preview with `force: false` and an explicit `filter` before making any destructive request. See [Purge](../documents/resource/custom-methods.md) for its setup, result and page-commit boundaries.
- A direct `IResourceMutation<Student>.DeleteAsync` with `Operations.Expunge` requests physical deletion. Application code using it directly owns the permission check and the decision whether the row must already be a tombstone.
- The add advisor clears `DeleteTime` by default. When importing a tombstone, explicitly pass `MutationOptions(IgnoreSoftDelete: true)` on that `AddAsync` call.

## See also

- [Soft-delete trait](../documents/entity/traits.md#isoftdelete)
- [Delete pipeline](../documents/resource/delete-pipeline.md)
- [Resource lifecycle requirements](../documents/resource/aip-interactions.md#lifecycle-and-unavailable-designs)
