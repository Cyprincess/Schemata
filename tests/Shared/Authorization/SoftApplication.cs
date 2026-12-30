using System;
using Schemata.Abstractions.Entities;
using Schemata.Authorization.Skeleton.Entities;

namespace Schemata.Authorization.Integration.Tests.Fixtures;

[System.ComponentModel.DataAnnotations.Schema.Table("SoftApplications")]
[CanonicalName("softApplications/{application}")]
[PrimaryKey(nameof(Uid))]
internal sealed class SoftApplication : SchemataApplication, ISoftDelete
{
    public DateTime? DeleteTime { get; set; }
    public DateTime? PurgeTime  { get; set; }
}
