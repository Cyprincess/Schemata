using System;
using Schemata.Abstractions.Entities;

namespace Schemata.Tests.Shared.Resources;

[CanonicalName("trashStudents/{trashStudent}")]
public class TrashStudent : Student, ISoftDelete
{
    #region ISoftDelete Members

    public DateTime? DeleteTime { get; set; }
    public DateTime? PurgeTime  { get; set; }

    #endregion
}
