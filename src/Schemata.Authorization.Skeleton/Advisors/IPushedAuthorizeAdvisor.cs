using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;

namespace Schemata.Authorization.Skeleton.Advisors;

/// <summary>
///     Advisors for the Pushed Authorization Request (PAR) endpoint pipeline.
/// </summary>
public interface IPushedAuthorizeAdvisor<TApplication> : IAdvisor<AuthorizeContext<TApplication>>
    where TApplication : SchemataApplication;
