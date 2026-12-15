using System;
using System.Security.Claims;
using Schemata.Authorization.Skeleton.Services;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Services;

/// <summary>
///     Default <see cref="IGrantSubjectClassifier" /> distinguishing service assertions where
///     <c>sub == client_id</c> (RFC 7523 §3.2) from delegated end-user subjects.
/// </summary>
public sealed class DefaultGrantSubjectClassifier : IGrantSubjectClassifier
{
    public string? Classify(string grantType, string? subject, string? clientId, ClaimsPrincipal? principal = null) {
        return ClassifySubject(grantType, subject, clientId);
    }

    internal static string? ClassifySubject(string grantType, string? subject, string? clientId) {
        if (string.IsNullOrWhiteSpace(subject)) {
            return null;
        }

        if (string.Equals(grantType, GrantTypes.JwtBearer, StringComparison.Ordinal)) {
            return string.Equals(subject, clientId, StringComparison.Ordinal)
                ? GrantSubjectKinds.Application
                : GrantSubjectKinds.EndUser;
        }

        return AuthorizationGrantContexts.KindOf(subject, grantType);
    }
}
