using Microsoft.EntityFrameworkCore;
using Schemata.Insight.Skeleton.Entities;

namespace Schemata.Insight.Http.Integration.Tests.Fixtures;

public class TestDbContext : DbContext
{
    public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }

    public DbSet<Student> Students { get; set; } = null!;

    public DbSet<Customer> Customers { get; set; } = null!;

    public DbSet<Buyer> Buyers { get; set; } = null!;

    public DbSet<Purchase> Purchases { get; set; } = null!;

    public DbSet<SchemataInsightSource> InsightSources { get; set; } = null!;

    public DbSet<TransportSource> TransportSources { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        // SchemataModelCustomizer wires JSON converters for DisplayNames / Descriptions
        // when registered via ReplaceService<IModelCustomizer>; this DbContext only needs
        // to declare keys explicitly.
        modelBuilder.Entity<SchemataInsightSource>().HasKey(s => s.Uid);
        modelBuilder.Entity<TransportSource>().HasBaseType((System.Type?)null).HasKey(s => s.Uid);
    }
}

[Schemata.Abstractions.Entities.CanonicalName("customSources/{custom_source}")]
[System.ComponentModel.DataAnnotations.Schema.Table("transport_sources")]
public sealed class TransportSource : SchemataInsightSource;
