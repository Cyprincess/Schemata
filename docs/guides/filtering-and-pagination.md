# Filtering and Pagination

Filter, sort and page the Student list after [Concurrency and Freshness](concurrency-and-freshness.md). You can also start from the single-type resource in [Getting Started](getting-started.md). The examples use `curl` and `jq` against the local HTTP listener on port 5000.

## Add the packages

When composing packages by hand, add the filter and order implementations:

```shell
dotnet add package --prerelease Schemata.Expressions.Aip
dotnet add package --prerelease Schemata.Expressions.Order
```

## Enable filtering and ordering

In `Program.cs`, add the imports and update the Resource registration inside the existing `UseSchemata` callback. Keep the request, detail and summary DTOs from [Object Mapping](object-mapping.md) and any other builder options you enabled:

```csharp
using Microsoft.AspNetCore.Builder;
using Schemata.Expressions.Aip;
using Schemata.Expressions.Order;
using Schemata.Expressions.Skeleton;

// Inside the existing UseSchemata callback:
schema.UseResource()
      .UseAip(entry => entry.Filtering = FilteringMode.Residual)
      .UseOrdering()
      .MapHttp()
      .Use<Student, StudentRequest, StudentDetail, StudentSummary>();
```

If using the single-type Getting Started branch, keep `.Use<Student>()` as the last call. AIP is the default filter language when enabled first. Residual mode lets the Student walkthrough evaluate substring matches within the scan limit when the repository cannot prepare them. `UseOrdering()` supplies the compiler for `order_by`.

## Filter and sort

Start the application and seed at least two students whose ages match the query. These requests create three on the Getting Started host:

```shell
url=http://localhost:5000/v1/students
for name in Alice Bob Charlie; do
  curl -fsS "$url" -H 'Content-Type: application/json' \
    -d "$(jq -cn --arg name "$name" '{full_name:$name,age:20}')"
done
```

Filter and order by entity fields. `:` tests substring matching for a string, and `AND` combines terms. `desc` selects descending order; without a suffix the field sorts ascending.

```shell
curl -fsS --get "$url" \
  --data-urlencode 'filter=age >= 18 AND full_name:"Ali"' \
  --data-urlencode 'order_by=age desc,full_name'
```

An invalid filter or order clause returns HTTP `422` with canonical `INVALID_ARGUMENT` and a field violation. The [Filtering reference](../documents/resource/filtering.md) lists supported operators, language selection and residual evaluation.

## Continue from the response token

Request one result and read `next_page_token` from the response:

```shell
page=$(curl -fsS --get "$url" \
  --data-urlencode 'filter=age >= 18' \
  --data-urlencode 'order_by=age desc,full_name' \
  --data-urlencode 'page_size=1')
printf '%s\n' "$page" | jq .students
token=$(printf '%s\n' "$page" | jq -er '.next_page_token')
```

Pass that opaque token back unchanged. Here `page_size=2` changes the size without restarting the list:

```shell
curl -fsS --get "$url" \
  --data-urlencode 'filter=age >= 18' \
  --data-urlencode 'order_by=age desc,full_name' \
  --data-urlencode 'page_size=2' \
  --data-urlencode "page_token=$token"
```

Keep the same caller and the same `parent`, `filter`, `language`, `order_by` and `show_deleted` values on each request. Omit `skip` unless you intend to add an offset. Omitting `page_size` on a continuation keeps the previous effective size under the current limit; explicit zero selects the default. Resource List detects completion from actual query results. Follow `next_page_token` until it is absent or empty, regardless of `total_size` or how many summaries a page contains. The total is exact by default and can be estimated or omitted by the server. See [pagination](../documents/resource/filtering.md#pagination) for policy settings and scope.

## Optional: include deleted resources

List excludes soft-deleted students by default. Start a separate listing with `show_deleted=true` to include tombstones:

```shell
curl -fsS --get "$url" --data-urlencode 'show_deleted=true'
```

## Verify

The query in [Filter and sort](#filter-and-sort) should include Alice from the seeded records and exclude Bob and Charlie. The first paginated request should return one student and a continuation. In the continued response, check that the page starts after the first result and contains at most two students. Run this sequence without concurrent writes so offset paging observes a stable query.

## Next steps

- [Query Caching](query-caching.md) for the read pipeline's caching options.
- [Validation](validation.md) for Create and Update bodies.

## See also

- [Filtering reference](../documents/resource/filtering.md) for exact page size, token, count and error rules.
- [AIP expressions](../documents/expressions/aip.md) for the supported filter grammar.
