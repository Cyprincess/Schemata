using Microsoft.EntityFrameworkCore;

namespace Schemata.Entity.EntityFrameworkCore.Integration.Tests.Fixtures;

public class TestDbContext : DbContext
{
    public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }

    public DbSet<Student> Students { get; set; } = null!;

    public DbSet<Course> Courses { get; set; } = null!;

    public DbSet<NestedThing> NestedThings { get; set; } = null!;

    public DbSet<StampedNestedThing> StampedNestedThings { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        var student = modelBuilder.Entity<Student>();
        student.Property(row => row.FullName).UseCollation("NOCASE");
        student.Property(row => row.BinaryName).UseCollation("BINARY");
        student.Property(row => row.TrimmedName).UseCollation("RTRIM");
        student.Property(row => row.ConvertedName).HasConversion(value => value == null ? null : value.Trim(), value => value);
        student.Property(row => row.ConvertedScore).HasConversion(value => -value, value => -value);
    }
}
