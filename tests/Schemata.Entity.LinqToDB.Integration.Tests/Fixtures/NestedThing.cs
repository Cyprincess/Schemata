using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using Schemata.Abstractions.Entities;

namespace Schemata.Entity.LinqToDB.Integration.Tests.Fixtures;

/// <summary>
///     Exercises the declared-column conversion contract: <see cref="Map" /> is a nested
///     dictionary outside the automatic JSON eligibility set but carries an explicit
///     <c>[Column]</c> declaration, while <see cref="SimpleMap" /> and <see cref="Tags" />
///     stay inside the automatic set as controls.
/// </summary>
[Table("NestedThings")]
[PrimaryKey(nameof(Uid))]
public class NestedThing : IIdentifier, ICanonicalName
{
    [Column(TypeName = "TEXT")]
    public Dictionary<string, List<string>>? Map { get; set; }

    public Dictionary<string, string>? SimpleMap { get; set; }

    public List<string>? Tags { get; private set; }

    public List<string> Computed => ["derived"];

    [global::LinqToDB.Mapping.ValueConverter(ConverterType = typeof(PrefixedMapConverter))]
    public Dictionary<string, string>? Converted { get; set; }

    public void SetTags(List<string> tags) => Tags = tags;

    public sealed class PrefixedMapConverter : global::LinqToDB.Mapping.ValueConverter<Dictionary<string, string>?, string?>
    {
        public PrefixedMapConverter() : base(
            value => Write(value), value => Read(value), false) { }

        private static string? Write(Dictionary<string, string>? map) =>
            map is not null ? "map:" + JsonSerializer.Serialize(map) : null;

        private static Dictionary<string, string>? Read(string? value) =>
            value is not null ? JsonSerializer.Deserialize<Dictionary<string, string>>(value.AsSpan(4)) : null;
    }

    [NotMapped]
    public List<string>? Transient { get; set; }

    #region ICanonicalName Members

    public string? Name          { get; set; }
    public string? CanonicalName { get; set; }

    #endregion

    #region IIdentifier Members

    public Guid Uid { get; set; }

    #endregion
}
