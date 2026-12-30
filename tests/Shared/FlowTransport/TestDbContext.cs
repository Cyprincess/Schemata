using Microsoft.EntityFrameworkCore;
using Schemata.Flow.Skeleton.Entities;

namespace Schemata.Tests.FlowTransport;

public class TestDbContext : DbContext
{
    public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }

#if FLOW_HTTP
    public DbSet<Student> Students { get; set; } = null!;
#endif

    public DbSet<SchemataProcess> Processes { get; set; } = null!;

    public DbSet<SchemataProcessToken> ProcessTokens { get; set; } = null!;

    public DbSet<SchemataProcessTransition> ProcessTransitions { get; set; } = null!;

    public DbSet<SchemataProcessSource> ProcessSources { get; set; } = null!;

    public DbSet<SchemataProcessCompensation> ProcessCompensations { get; set; } = null!;

    public DbSet<SchemataProcessParticipant> Participants { get; set; } = null!;
}
