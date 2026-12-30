using System;
using System.Collections.Generic;

namespace Schemata.Push.CloudEvents;

/// <summary>Strongly typed CloudEvents 1.0.2 event model with fixed <c>specversion = "1.0"</c>.</summary>
/// <param name="Id">Producer-assigned identifier unique within <paramref name="Source" />.</param>
/// <param name="Source">Non-empty URI-reference identifying the event producer context (spelling preserved).</param>
/// <param name="Type">Non-empty event type string.</param>
/// <param name="Attributes">Validated optional and extension context attributes.</param>
/// <param name="Data">Closed event payload representation.</param>
public sealed record CloudEvent(
    string                        Id,
    string                        Source,
    string                        Type,
    IReadOnlyList<CloudAttribute> Attributes,
    CloudData                     Data
)
{
    /// <summary>Fixed CloudEvents specification version (<c>1.0</c>).</summary>
    public string SpecVersion => CloudEventsConstants.SpecVersion;

    /// <summary>
    ///     Enumerates required context attributes (<c>specversion</c>, <c>id</c>, <c>source</c>,
    ///     <c>type</c>) followed by all optional and extension attributes in declaration order.
    /// </summary>
    public IEnumerable<CloudAttribute> AllAttributes() {
        yield return new("specversion", CloudAttributeKind.String, SpecVersion);
        yield return new("id", CloudAttributeKind.String, Id);
        yield return new("source", CloudAttributeKind.UriReference, Source);
        yield return new("type", CloudAttributeKind.String, Type);

        if (Attributes is null) {
            yield break;
        }

        for (var i = 0; i < Attributes.Count; i++) {
            yield return Attributes[i];
        }
    }

    /// <summary>Returns the optional or extension attribute named <paramref name="name" />, or <see langword="null" />.</summary>
    public CloudAttribute? FindAttribute(string name) {
        if (Attributes is null) {
            return null;
        }

        for (var i = 0; i < Attributes.Count; i++) {
            if (string.Equals(Attributes[i].Name, name, StringComparison.Ordinal)) {
                return Attributes[i];
            }
        }

        return null;
    }
}
