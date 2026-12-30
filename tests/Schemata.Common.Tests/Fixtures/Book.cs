using Schemata.Abstractions.Entities;

namespace Schemata.Common.Tests.Fixtures;

[CanonicalName("publishers/{publisher}/books/{book}")]
public class Book : ICanonicalName
{
    public string? Publisher { get; set; }

    public string? Name { get; set; }

    public string? CanonicalName { get; set; }
}
