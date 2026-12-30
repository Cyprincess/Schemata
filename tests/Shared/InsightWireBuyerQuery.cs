using System.Text.Json.Serialization;

namespace Schemata.Insight.Integration.Tests.Fixtures;

public sealed class WireBuyerQuery
{
    public int Id { get; set; }
    public string? FullName { get; set; }
    public System.Collections.Generic.List<WireOrderQuery> Orders { get; set; } = [];
    [JsonIgnore] public string? Secret { get; set; }
}

public sealed class WireOrderQuery
{
    public string? Status { get; set; }
    public long Amount { get; set; }
    public System.Collections.Generic.Dictionary<string, string> Meta { get; set; } = new();
}
