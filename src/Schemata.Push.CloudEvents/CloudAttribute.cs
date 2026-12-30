namespace Schemata.Push.CloudEvents;

/// <summary>The seven context attribute value types defined by CloudEvents 1.0.2.</summary>
public enum CloudAttributeKind
{
    Boolean,
    Integer,
    String,
    Binary,
    Uri,
    UriReference,
    Timestamp,
}

/// <summary>Typed CloudEvents context attribute storing its canonical string representation alongside its exact type kind.</summary>
/// <param name="Name">Lowercase ASCII attribute name (<c>[a-z0-9]+</c>).</param>
/// <param name="Kind">CloudEvents Core type system kind.</param>
/// <param name="Canonical">Validated canonical string value matching <paramref name="Kind" />.</param>
public sealed record CloudAttribute(string Name, CloudAttributeKind Kind, string Canonical);
