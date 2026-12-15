# Reports

Generate a persisted Student roster and read its snapshot rows over HTTP. Start with the Student app
from [Getting Started](getting-started.md) and the `students` source from [Insight](insight.md).
Use a development database with at least three students so you can verify a continuation.

## Add the packages

```shell
dotnet add package --prerelease Schemata.Report.Foundation
dotnet add package --prerelease Schemata.Report.Http
dotnet add package --prerelease Schemata.Scheduling.Foundation
dotnet add package --prerelease Schemata.Scheduling.Http
```

Report writes the snapshot. Scheduling provides the operation returned by generation, including
when the request runs synchronously.

## Map the persisted entities

Extend the existing `AppDbContext`. Retain your Student mapping and add these mappings in
`OnModelCreating(ModelBuilder modelBuilder)`, after the call to `base.OnModelCreating(modelBuilder)`:

```csharp
using Schemata.Report.Skeleton.Entities;
using Schemata.Scheduling.Skeleton.Entities;

// Inside OnModelCreating:
modelBuilder.Entity<SchemataReport>(report => {
    report.HasKey(row => row.Uid);
    report.OwnsOne(row => row.Retention);
});
modelBuilder.Entity<SchemataReportSnapshot>().HasKey(row => row.Uid);
modelBuilder.Entity<SchemataReportSnapshotChunk>().HasKey(row => row.Uid);
modelBuilder.Entity<SchemataJob>().HasKey(row => row.Uid);
modelBuilder.Entity<SchemataJobExecution>().HasKey(row => row.Uid);
```

Apply a migration that adds the tables. If you use `EnsureCreated` from Getting Started, point the
app at a new development database instead and seed its Student rows again; that startup path creates
an empty database rather than migrating an existing one.

## Register repositories and naming

Add the following to the existing `schema.ConfigureServices(services => { … })` callback. Keep the
existing context factory and Student repository. If you already followed [Scheduling](scheduling.md),
reuse its repositories, store, and naming registrations rather than registering them a second time.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository.Advisors;
using Schemata.Report.Skeleton.Entities;
using Schemata.Scheduling.Skeleton.Entities;

services.AddRepository<SchemataReport, EfCoreRepository<AppDbContext, SchemataReport>>();
services.AddRepository<SchemataReportSnapshot, EfCoreRepository<AppDbContext, SchemataReportSnapshot>>();
services.AddRepository<SchemataReportSnapshotChunk, EfCoreRepository<AppDbContext, SchemataReportSnapshotChunk>>();
services.AddRepository<SchemataJob, EfCoreRepository<AppDbContext, SchemataJob>>();
services.AddRepository<SchemataJobExecution, EfCoreRepository<AppDbContext, SchemataJobExecution>>();
services.AddSchemataSchedulingRepositoryStore();

services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataReport>, ReportStorageNames<SchemataReport>>());
services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataReportSnapshot>, ReportStorageNames<SchemataReportSnapshot>>());
services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataReportSnapshotChunk>, ReportStorageNames<SchemataReportSnapshotChunk>>());
services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJob>, ReportStorageNames<SchemataJob>>());
services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJobExecution>, ReportStorageNames<SchemataJobExecution>>());
```

Add the naming advisor in `ReportStorageNames.cs`. This example assigns an ID only when the caller
or another advisor has not set one. Its order precedes canonical-name derivation.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;

public sealed class ReportStorageNames<TEntity> : IRepositoryAddAdvisor<TEntity>
    where TEntity : class, ICanonicalName
{
    public int Order => 0;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext context, IRepository<TEntity> repository, TEntity entity,
        MutationOptions options, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(entity.Name))
            entity.Name = Guid.NewGuid().ToString("N");

        return Task.FromResult(AdviseResult.Continue);
    }
}
```

## Define and expose the report

Keep `using Schemata.Report.Skeleton.Entities;` in the host file for the two resource types.

Keep your existing `UseInsight` source registration. Add the following to the `UseSchemata`
callback. Put the `Map` calls on your existing Mapster builder if it is already configured.
If Scheduling is enabled, add `MapHttp()` to that existing builder.

```csharp
using Microsoft.AspNetCore.Builder;

var mapper = schema.UseMapster();
mapper.Map<SchemataReport, SchemataReport>();
mapper.Map<SchemataReportSnapshot, SchemataReportSnapshot>();

schema.UseScheduling().MapHttp();

var reports = schema.UseReport();
reports.Define("student-roster", definition => definition
    .From("students", alias: "student")
    .Select("full_name")
    .Select("age"));
reports.MapHttp();
```

Use the definition's registered name `student-roster` for generation. The snapshot's stored resource
name begins with `reports/student-roster/snapshots/`. Periodic scheduling is optional and remains
disabled in this walkthrough.

## Verify

Start the app with `dotnet run`. Substitute the URL your host prints if it differs from the example.
Generate a persisted snapshot synchronously:

```shell
curl -X POST http://localhost:5000/v1/reports:generate \
     -H 'Content-Type: application/json' \
     -d '{"name":"student-roster","persist":true,"sync":true}'
```

Check that `done` is `true` and the operation has a response rather than an error. Poll using the
returned operation `name`. Set `operation_name` and `snapshot_name` to the names returned by your
host, rather than the placeholders below. On a fresh database, the list contains the header from the
run you just generated; otherwise match its `operation` to the operation you received.

```shell
operation_name='operations/<operation>'
curl "http://localhost:5000/v1/${operation_name}"
curl http://localhost:5000/v1/reports/student-roster/snapshots

snapshot_name='reports/student-roster/snapshots/<snapshot>'
curl --get "http://localhost:5000/v1/${snapshot_name}:read" \
     --data-urlencode 'page_size=2'
```

Check that the rows contain `full_name` and `age`. Copy the returned `next_page_token` and send it
with the same page size. The final page of the completed snapshot omits the token.

```shell
page_token='<next_page_token>'
curl --get "http://localhost:5000/v1/${snapshot_name}:read" \
     --data-urlencode 'page_size=2' \
     --data-urlencode "page_token=${page_token}"
```

## Next steps

- [Scheduled report](../cookbook/scheduled-report.md): run this definition periodically and retain snapshots.
- [Federated query](../cookbook/federated-query.md): build a joined and aggregated Insight query.

## See also

- [Report definitions](../documents/report/definitions.md)
- [Report snapshots](../documents/report/snapshots.md)
- [Report transports](../documents/report/transports.md)
