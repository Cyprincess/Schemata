using System.Text.Json.Serialization;

namespace Schemata.Report.Testing;

public sealed class SourceQuery
{
    public int Value { get; set; }
    [JsonIgnore] public int Secret { get; set; }
}
