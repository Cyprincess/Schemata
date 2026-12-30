using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Schemata.Abstractions.Entities;

namespace Schemata.Entity.LinqToDB.Integration.Tests.Fixtures;

[Table("Students")]
[PrimaryKey(nameof(Uid))]
public class Student : IIdentifier, ICanonicalName, IConcurrency, ISoftDelete, ITimestamp
{
    [global::LinqToDB.Mapping.Column(DbType = "TEXT COLLATE NOCASE")]
    public string? FullName { get; set; }
    public int     Age      { get; set; }
    public int     Grade    { get; set; }
    public string[]? Members { get; set; }

    [global::LinqToDB.Mapping.Column(DbType = "TEXT COLLATE BINARY")]
    public string? BinaryName { get; set; }

    [NotMapped]
    public string? LocalName => FullName;

    public int? Score { get; set; }

    [global::LinqToDB.Mapping.ValueConverter(ConverterType = typeof(ReverseScoreConverter))]
    public int ConvertedScore { get; set; }

    public sealed class ReverseScoreConverter : global::LinqToDB.Mapping.ValueConverter<int, int>
    {
        public ReverseScoreConverter() : base(value => -value, value => -value, false) { }
    }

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
