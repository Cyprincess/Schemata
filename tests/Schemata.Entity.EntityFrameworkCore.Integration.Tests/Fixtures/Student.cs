using System;
using System.ComponentModel.DataAnnotations;
using Schemata.Abstractions.Entities;

namespace Schemata.Entity.EntityFrameworkCore.Integration.Tests.Fixtures;

[CanonicalName("students/{student}")]
[PrimaryKey(nameof(Uid))]
public class Student : IIdentifier, ICanonicalName, IConcurrency, ISoftDelete, ITimestamp
{
    public string? FullName { get; set; }
    public int     Age      { get; set; }
    public int     Grade    { get; set; }
    public string[]? Members { get; set; }
    public string? BinaryName { get; set; }

    public string? SecondBinaryName { get; set; }

    public string? TrimmedName { get; set; }

    public string? ConvertedName { get; set; }
    public int? Score { get; set; }
    public int ConvertedScore { get; set; }

    #region ICanonicalName Members

    public string? Name          { get; set; }
    public string? CanonicalName { get; set; }

    #endregion

    #region IConcurrency Members

    [ConcurrencyCheck]
    public Guid Timestamp { get; set; }

    #endregion

    #region IIdentifier Members

    public Guid Uid { get; set; }

    #endregion

    #region ISoftDelete Members

    public DateTime? DeleteTime { get; set; }
    public DateTime? PurgeTime  { get; set; }

    #endregion

    #region ITimestamp Members

    public DateTime? CreateTime { get; set; }
    public DateTime? UpdateTime { get; set; }

    #endregion
}
