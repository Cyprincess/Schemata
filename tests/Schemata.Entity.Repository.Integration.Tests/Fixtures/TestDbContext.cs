using Microsoft.EntityFrameworkCore;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Entity.Repository.Integration.Tests.Fixtures;

public class TestDbContext : DbContext
{
    public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }

    public DbSet<SchemataProcess> SchemataProcesses => Set<SchemataProcess>();
    public DbSet<SchemataJob> SchemataJobs => Set<SchemataJob>();
}
