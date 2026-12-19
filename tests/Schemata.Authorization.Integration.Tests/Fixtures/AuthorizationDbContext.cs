using Microsoft.EntityFrameworkCore;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Security.Skeleton.Entities;

namespace Schemata.Authorization.Integration.Tests.Fixtures;

public class AuthorizationDbContext : DbContext
{
    public AuthorizationDbContext(DbContextOptions<AuthorizationDbContext> options) : base(options) { }

    public DbSet<SchemataApplication> Applications { get; set; } = null!;

    public DbSet<SchemataAuthorization> Authorizations { get; set; } = null!;

    public DbSet<SchemataScope> Scopes { get; set; } = null!;

    public DbSet<SchemataSubjectMapping> SubjectMappings { get; set; } = null!;

    public DbSet<SchemataSecurity> Securities { get; set; } = null!;

    public DbSet<TestSubject> Subjects { get; set; } = null!;

    public DbSet<SchemataToken> Tokens { get; set; } = null!;

    public DbSet<ApplicationLifecycleShould.SoftApplication> SoftApplications { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.Entity<ApplicationLifecycleShould.SoftApplication>().HasBaseType((System.Type?)null);
        modelBuilder.Entity<SchemataUser>();
        modelBuilder.Entity<SchemataRole>();
        modelBuilder.Entity<SchemataUserClaim>();
        modelBuilder.Entity<SchemataRoleClaim>();
        modelBuilder.Entity<SchemataUserLogin>();
        modelBuilder.Entity<SchemataUserToken>();
        modelBuilder.Entity<SchemataUserRole>();
    }
}
