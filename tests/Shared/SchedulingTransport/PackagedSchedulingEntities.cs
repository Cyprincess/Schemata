using Microsoft.EntityFrameworkCore;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Tests.SchedulingTransport;

[CanonicalName("jobs/{job}")]
#if SCHEDULING_HTTP
[ResourcePackage("jobs-api")]
#else
[ResourcePackage("jobs_api")]
#endif
public sealed class PackagedJob : SchemataJob;

[CanonicalName("operations/{operation}")]
#if SCHEDULING_HTTP
[ResourcePackage("executions-api")]
#else
[ResourcePackage("executions_api")]
#endif
public sealed class PackagedExecution : SchemataJobExecution;

public sealed class PackagedSchedulingDbContext(DbContextOptions<PackagedSchedulingDbContext> options) : DbContext(options)
{
    public DbSet<PackagedJob> Jobs => Set<PackagedJob>();
    public DbSet<PackagedExecution> Executions => Set<PackagedExecution>();
}
