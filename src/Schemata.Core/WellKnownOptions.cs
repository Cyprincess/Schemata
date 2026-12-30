using System;
using System.Collections.Generic;
using System.Linq;

namespace Schemata.Core;

/// <summary>
///     Configures the well-known endpoint routes mapped by <see cref="Features.SchemataWellKnownFeature" />,
///     supporting optional single or multiple route prefixes before <c>/.well-known/</c>.
/// </summary>
public class WellKnownOptions
{
    private readonly List<string>                                        _prefixes = [];
    private readonly List<(string? Prefix, string Suffix, Delegate Handler)> _entries  = [];

    /// <summary>Configured route prefixes applied to unprefixed mappings.</summary>
    public IReadOnlyList<string> Prefixes => _prefixes;

    /// <summary>Resolved full route templates keyed case-insensitively to their endpoint handlers.</summary>
    public IReadOnlyDictionary<string, Delegate> Endpoints => BuildEndpoints();

    /// <summary>Registers a route prefix applied to unprefixed <see cref="Map(string, Delegate)" /> entries.</summary>
    public WellKnownOptions AddPrefix(string? prefix) {
        var normalized = NormalizePrefix(prefix);
        if (!_prefixes.Contains(normalized, StringComparer.OrdinalIgnoreCase)) {
            _prefixes.Add(normalized);
        }

        return this;
    }

    /// <summary>Registers a well-known suffix mapped under all configured <see cref="Prefixes" /> (or root).</summary>
    public WellKnownOptions Map(string suffix, Delegate handler) {
        ArgumentNullException.ThrowIfNull(handler);
        _entries.Add((null, NormalizeSuffix(suffix), handler));
        return this;
    }

    /// <summary>Registers a well-known suffix under an explicit prefix (<c>""</c> targets the root origin).</summary>
    public WellKnownOptions Map(string? prefix, string suffix, Delegate handler) {
        ArgumentNullException.ThrowIfNull(handler);
        _entries.Add((NormalizePrefix(prefix), NormalizeSuffix(suffix), handler));
        return this;
    }

    /// <summary>Determines whether the resolved route for <paramref name="prefix" /> and <paramref name="suffix" /> is mapped.</summary>
    public bool Contains(string? prefix, string suffix) =>
        Endpoints.ContainsKey(Route(NormalizePrefix(prefix), NormalizeSuffix(suffix)));

    private Dictionary<string, Delegate> BuildEndpoints() {
        IReadOnlyList<string> activePrefixes = _prefixes.Count > 0 ? _prefixes : [string.Empty];
        var                   endpoints      = new Dictionary<string, Delegate>(StringComparer.OrdinalIgnoreCase);

        foreach (var (prefix, suffix, handler) in _entries) {
            if (prefix is not null) {
                endpoints[Route(prefix, suffix)] = handler;
                continue;
            }

            foreach (var activePrefix in activePrefixes) {
                endpoints[Route(activePrefix, suffix)] = handler;
            }
        }

        return endpoints;
    }

    private static string NormalizePrefix(string? prefix) {
        if (string.IsNullOrWhiteSpace(prefix)) {
            return string.Empty;
        }

        var trimmed = prefix.Trim().Trim('/');
        return trimmed.Length == 0 ? string.Empty : $"/{trimmed}";
    }

    private static string NormalizeSuffix(string suffix) {
        ArgumentException.ThrowIfNullOrWhiteSpace(suffix);
        return suffix.Trim('/');
    }

    private static string Route(string prefix, string suffix) => $"{prefix}/.well-known/{suffix}";
}
