using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;

namespace Schemata.Tenancy.Skeleton;

/// <summary>Opens a service scope owned by the selected execution identity.</summary>
/// <typeparam name="TTenant">The tenant catalog entity type.</typeparam>
public interface ITenantServiceScopeFactory<TTenant> where TTenant : SchemataTenant
{
    /// <summary>Creates a scope; tenant scopes and their nested scopes must be disposed asynchronously.</summary>
    ValueTask<AsyncServiceScope> CreateAsync(TenantIdentity identity, CancellationToken ct = default);
}
