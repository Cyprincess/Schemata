using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;

namespace Schemata.Authorization.Skeleton.Advisors;

/// <summary>Admits an authenticated introspection caller before the token store is accessed.</summary>
/// <typeparam name="TApplication">The authenticated application type.</typeparam>
public interface IIntrospectionAdmissionAdvisor<TApplication> : IAdvisor<TApplication>
    where TApplication : SchemataApplication;

/// <summary>
///     Advisors for the token introspection endpoint pipeline,
///     per <seealso href="https://www.rfc-editor.org/rfc/rfc7662.html">RFC 7662: OAuth 2.0 Token Introspection</seealso>
///     .
/// </summary>
public interface IIntrospectionAdvisor<TApplication> : IAdvisor<IntrospectionContext<TApplication>>
    where TApplication : SchemataApplication;
