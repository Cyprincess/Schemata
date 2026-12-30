using System.Threading;
using System.Threading.Tasks;
using Schemata.Tenancy.Skeleton.Entities;

namespace Schemata.Tenancy.Skeleton;

/// <summary>
///     Initializes the request-scoped tenant context.
/// </summary>
/// <typeparam name="TTenant">The tenant entity type.</typeparam>
/// <remarks>
///     The original request scope owns this instance for both stages. A stage with no match keeps
///     the previous selection; bound tenant scopes expose a separate read-only catalog snapshot.
/// </remarks>
public interface ITenantContextInitializer<TTenant> : ITenantContextAccessor<TTenant>
    where TTenant : SchemataTenant
{
    /// <summary>Resolves and initializes the tenant context for the specified request stage.</summary>
    Task InitializeAsync(TenantResolutionStage stage, CancellationToken ct);

    /// <summary>Initializes the tenant context with an explicit tenant instance.</summary>
    Task InitializeAsync(TTenant tenant, CancellationToken ct);
}
