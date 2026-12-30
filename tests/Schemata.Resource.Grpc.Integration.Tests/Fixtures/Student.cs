using System;
using System.ComponentModel.DataAnnotations;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Tests.ResourceTransport;

namespace Schemata.Resource.Grpc.Integration.Tests.Fixtures;

[CanonicalName("students/{Student}")]
[Microsoft.EntityFrameworkCore.PrimaryKey(nameof(Uid))]
public class Student : IIdentifier, IReturnRecordSource, IConcurrency, IFreshness, IValidation, IUpdateMask, ITimestamp, IAllowMissing
{
    public string? FullName { get; set; }
    public int     Age      { get; set; }
    public int     Grade    { get; set; }

    #region ICanonicalName Members

    public string? Name          { get; set; }
    public string? CanonicalName { get; set; }

    #endregion

    #region IConcurrency Members

    [ConcurrencyCheck]
    public Guid Timestamp { get; set; }

    #endregion

    #region IFreshness Members

    public string? EntityTag { get; set; }

    #endregion

    #region IIdentifier Members

    public Guid Uid { get; set; }

    #endregion

    #region IUpdateMask Members

    public string? UpdateMask { get; set; }

    #endregion

    #region IValidation Members

    public bool ValidateOnly { get; set; }

    #endregion

    public DateTime? CreateTime { get; set; }
    public DateTime? UpdateTime { get; set; }
    public bool AllowMissing { get; set; }
}
