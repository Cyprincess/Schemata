using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Services;

/// <summary>Selects the declared client credential and protocol fields for an endpoint.</summary>
internal sealed class ClientAuthenticationHeaders
{
    private readonly HashSet<string> _declared;

    internal ClientAuthenticationHeaders(IEnumerable<string> declared) {
        _declared = new(declared, StringComparer.OrdinalIgnoreCase) { Headers.Authorization };
    }

    internal Dictionary<string, List<string?>>? Project(IHeaderDictionary headers, bool includeDpop) =>
        Select(headers, name => Contains(name, includeDpop));

    internal Dictionary<string, List<string?>>? Project(Dictionary<string, List<string?>>? headers, bool includeDpop) =>
        Select(headers, name => Contains(name, includeDpop));

    internal static Dictionary<string, List<string?>>? ForMethod(
        Dictionary<string, List<string?>>? headers, IReadOnlyCollection<string> names
    ) => names.Count == 0 ? null : Select(headers, name => {
        foreach (var declared in names) {
            if (string.Equals(name, declared, StringComparison.OrdinalIgnoreCase)) {
                return true;
            }
        }
        return false;
    });

    private bool Contains(string name, bool includeDpop) =>
        _declared.Contains(name) || includeDpop && string.Equals(name, Headers.Dpop, StringComparison.OrdinalIgnoreCase);

    private static Dictionary<string, List<string?>>? Select<TValues>(
        IEnumerable<KeyValuePair<string, TValues>>? headers, Func<string, bool> include
    ) where TValues : IEnumerable<string?> {
        if (headers is null) {
            return null;
        }

        Dictionary<string, List<string?>>? selected = null;
        foreach (var (name, values) in headers) {
            if (!include(name)) {
                continue;
            }

            selected ??= new(StringComparer.OrdinalIgnoreCase);
            if (!selected.TryGetValue(name, out var list)) {
                selected.Add(name, list = []);
            }

            if (values is not null) {
                list.AddRange(values);
            }
        }

        return selected;
    }
}
