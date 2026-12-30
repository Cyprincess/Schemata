using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Tests.ResourceTransport;

namespace Schemata.Resource.Http.Integration.Tests.Fixtures;

[CanonicalName("students/{student}")]
[Microsoft.EntityFrameworkCore.PrimaryKey(nameof(Uid))]
[ResourceMethod("preview", typeof(PreviewHandler<Student>), Method = ResourceHttpMethod.Get)]
public class Student : IIdentifier, IReturnRecordSource, IConcurrency, IFreshness, IValidation, IUpdateMask, ITimestamp, IAllowMissing
{
    public string? FullName { get; set; }
    public int     Age      { get; set; }
    public int     Grade    { get; set; }
    public List<string> Tags { get; set; } = [];
    public List<string> OtherTags { get; set; } = [];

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
