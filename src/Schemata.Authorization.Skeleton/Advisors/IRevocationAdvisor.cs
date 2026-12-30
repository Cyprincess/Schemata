using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Security.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Models;

namespace Schemata.Authorization.Skeleton.Advisors;

/// <summary>Admits an authenticated revocation caller before the token store is accessed.</summary>
/// <typeparam name="TApplication">The authenticated application type.</typeparam>
public interface IRevocationAdmissionAdvisor<TApplication> : IAdvisor<TApplication>
    where TApplication : SchemataApplication;

/// <summary>
///     Advisors for the token revocation endpoint pipeline,
///     per <seealso href="https://www.rfc-editor.org/rfc/rfc7009.html">RFC 7009: OAuth 2.0 Token Revocation</seealso>.
/// </summary>
public interface IRevocationAdvisor<TApplication> : IAdvisor<TApplication, RevokeRequest, SchemataToken>
    where TApplication : SchemataApplication;
