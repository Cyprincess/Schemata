using System;
using System.Collections.Generic;
using System.Linq;
using Schemata.Authorization.Skeleton.Entities;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Managers;

/// <summary>
///     Shared metadata predicates and canonicalization for <see cref="SchemataApplication" />,
///     consumed by the application manager, dynamic client registration, discovery, the
///     authorization endpoint, and test fakes so every surface judges grant, response-type,
///     and scope admission identically.
/// </summary>
internal static class SchemataApplicationMetadata
{
    /// <summary>
    ///     Canonicalizes a space-delimited <c>response_type</c> value by trimming, splitting, and
    ///     sorting its components ordinally, so <c>"code id_token"</c> and
    ///     <c>"id_token code"</c> compare equal.
    /// </summary>
    public static string CanonicalizeResponseType(string value) {
        var components = value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Array.Sort(components, StringComparer.Ordinal);
        return string.Join(' ', components);
    }

    /// <summary>
    ///     Canonicalizes every configured response type and drops duplicates, so discovery
    ///     advertises exactly the combinations the authorization endpoint accepts.
    /// </summary>
    public static List<string> CanonicalizeResponseTypes(IEnumerable<string> responseTypes) {
        return responseTypes.Select(CanonicalizeResponseType)
                            .Distinct(StringComparer.Ordinal)
                            .ToList();
    }

    /// <summary>
    ///     Whether the server's configured response types include
    ///     <paramref name="responseType" />, comparing both sides in canonical component order.
    /// </summary>
    public static bool IsSupportedResponseType(IEnumerable<string> supported, string responseType) {
        var canonical = CanonicalizeResponseType(responseType);

        return supported.Any(value => string.Equals(CanonicalizeResponseType(value), canonical, StringComparison.Ordinal));
    }

    /// <summary>Whether the application lists <paramref name="grantType" /> in its <c>grant_types</c>.</summary>
    public static bool HasGrantType(SchemataApplication application, string grantType) {
        return application.GrantTypes?.Contains(grantType) == true;
    }

    /// <summary>
    ///     Whether the application lists <paramref name="responseType" /> in its
    ///     <c>response_types</c>, comparing both sides in canonical component order.
    /// </summary>
    public static bool HasResponseType(SchemataApplication application, string responseType) {
        var types = application.ResponseTypes;
        if (types is null || types.Count == 0) {
            return false;
        }

        var canonical = CanonicalizeResponseType(responseType);
        return types.Select(CanonicalizeResponseType).Contains(canonical);
    }

    internal static string EffectiveAuthMethod(SchemataApplication application) =>
        application.TokenEndpointAuthMethod ?? ClientAuthMethods.ClientSecretBasic;

    internal static bool RequiresClientSecret(SchemataApplication application) =>
        EffectiveAuthMethod(application) switch {
            ClientAuthMethods.ClientSecretJwt => true,
            ClientAuthMethods.ClientSecretBasic or ClientAuthMethods.ClientSecretPost => application.IsConfidential,
            _ => false,
        };

    /// <summary>Whether the application lists <paramref name="scope" /> in its <c>scope</c> string.</summary>
    public static bool HasScope(SchemataApplication application, string scope) {
        return application.Scope?.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                          .Contains(scope) == true;
    }
}
