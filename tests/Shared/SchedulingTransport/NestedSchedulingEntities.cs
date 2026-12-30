using Microsoft.EntityFrameworkCore;
using Schemata.Abstractions.Entities;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Tests.SchedulingTransport;

[CanonicalName("jobs/{job}/executions/{execution}")]
public sealed class NestedExecution : SchemataJobExecution;

public sealed class NestedSchedulingDbContext(DbContextOptions<NestedSchedulingDbContext> options) : DbContext(options)
{
    public DbSet<SchemataJob> Jobs => Set<SchemataJob>();
    public DbSet<NestedExecution> Executions => Set<NestedExecution>();
}
