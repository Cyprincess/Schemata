using System;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Schemata.Abstractions.Entities;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Entities;
using IndexAttribute = Schemata.Abstractions.Entities.IndexAttribute;

namespace Schemata.TestFixtures;

[Table("TenantJobs")]
[CanonicalName("jobs/{job}")]
[Index(nameof(Key), IsUnique = true, Filter = "TenantUid IS NULL")]
[Index(nameof(TenantUid), nameof(Key), IsUnique = true, Filter = "TenantUid IS NOT NULL")]
public sealed class TenantJob : SchemataJob, ITenant
{
    [JsonIgnore]
    public Guid? TenantUid { get; set; }
}

[Table("TenantJobExecutions")]
[CanonicalName("operations/{operation}")]
public sealed class TenantJobExecution : SchemataJobExecution, ITenant
{
    [JsonIgnore]
    public Guid? TenantUid { get; set; }
}

internal sealed class TenantSchedulingDatabase(DbContextOptions<TenantSchedulingDatabase> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder model) {
        model.Entity<SchemataTenant>().Ignore(row => row.Hosts);
        model.Entity<SchemataTenantHost>();
        model.Entity<TenantJob>();
        model.Entity<TenantJobExecution>();
        base.OnModelCreating(model);
    }
}
