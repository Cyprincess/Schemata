using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Schemata.Advice.Generator;

internal sealed class AdvisorInterfaceInfo : IEquatable<AdvisorInterfaceInfo>
{
    public AdvisorInterfaceInfo(
        string    displayName,
        string    hintName,
        string    constructedAdvisorType,
        Location? diagnosticLocation,
        string?   methodAccessibility
    ) {
        DisplayName            = displayName;
        HintName               = hintName;
        ConstructedAdvisorType = constructedAdvisorType;
        DiagnosticLocation     = diagnosticLocation;
        MethodAccessibility    = methodAccessibility;
    }

    public string DisplayName { get; }

    public string HintName { get; }

    public string ConstructedAdvisorType { get; }

    public Location? DiagnosticLocation { get; }

    /// <summary><see langword="null" /> when the declaration is inaccessible from generated
    /// top-level code and only merits a diagnostic.</summary>
    public string? MethodAccessibility { get; }

    public List<string> InterfaceTypeParameters  { get; } = [];
    public List<string> InterfaceTypeConstraints { get; } = [];
    public List<string> AdvisorTypeArguments     { get; } = [];
    public List<string> RunMethodParameters      { get; } = [];
    public List<string> RunMethodArguments       { get; } = [];

    public bool Equals(AdvisorInterfaceInfo? other) {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return DisplayName            == other.DisplayName
            && HintName               == other.HintName
            && ConstructedAdvisorType == other.ConstructedAdvisorType
            && MethodAccessibility    == other.MethodAccessibility
            && object.Equals(DiagnosticLocation, other.DiagnosticLocation)
            && InterfaceTypeParameters.SequenceEqual(other.InterfaceTypeParameters)
            && InterfaceTypeConstraints.SequenceEqual(other.InterfaceTypeConstraints)
            && AdvisorTypeArguments.SequenceEqual(other.AdvisorTypeArguments)
            && RunMethodParameters.SequenceEqual(other.RunMethodParameters)
            && RunMethodArguments.SequenceEqual(other.RunMethodArguments);
    }

    public override bool Equals(object? obj) {
        return obj is AdvisorInterfaceInfo other && Equals(other);
    }

    public override int GetHashCode() {
        unchecked {
            var hash = 17;
            hash = hash * 31 + DisplayName.GetHashCode();
            hash = hash * 31 + HintName.GetHashCode();
            hash = hash * 31 + (MethodAccessibility?.GetHashCode() ?? 0);
            hash = hash * 31 + (DiagnosticLocation?.GetHashCode() ?? 0);
            hash = hash * 31 + ContentHash(InterfaceTypeParameters);
            hash = hash * 31 + ContentHash(InterfaceTypeConstraints);
            hash = hash * 31 + ContentHash(AdvisorTypeArguments);
            hash = hash * 31 + ContentHash(RunMethodParameters);
            hash = hash * 31 + ContentHash(RunMethodArguments);
            hash = hash * 31 + ConstructedAdvisorType.GetHashCode();
            return hash;
        }

        static int ContentHash(List<string> values) {
            var h = 19;
            foreach (var v in values) {
                h = h * 31 + StringComparer.Ordinal.GetHashCode(v);
            }
            return h;
        }
    }
}
