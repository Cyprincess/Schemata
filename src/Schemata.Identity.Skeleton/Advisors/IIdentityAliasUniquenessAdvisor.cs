using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Entity.Repository;

namespace Schemata.Identity.Skeleton.Advisors;

/// <summary>Checks alias uniqueness after manager normalization within the pending write transaction.</summary>
public interface IIdentityAliasUniquenessAdvisor<TUser> : IAdvisor<Operations, TUser, IUnitOfWork>;
