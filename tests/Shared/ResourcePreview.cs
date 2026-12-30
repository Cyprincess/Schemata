using System.Linq;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common.Errors;
using Schemata.Dispatch;
using Schemata.Entity.Repository;

namespace Schemata.Tests.ResourceTransport;

public sealed class PreviewResourceRequest<TEntity> : ICanonicalName, IFreshness, ICommand<TEntity>, IRequestPrincipal
    where TEntity : class, ICanonicalName
{
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
    public string? EntityTag { get; set; }

    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }
}

public sealed class PreviewHandler<TEntity>(IRepository<TEntity> repository)
    : IRequestHandler<PreviewResourceRequest<TEntity>, TEntity>
    where TEntity : class, ICanonicalName
{
    public async Task<TEntity> HandleAsync(PreviewResourceRequest<TEntity> request, AdviceContext context,
        CancellationToken ct = default) {
        var entity = await repository.SingleOrDefaultAsync(
            query => query.Where(row => row.CanonicalName == request.CanonicalName), ct);
        return entity ?? throw SchemataResourceErrors.NotFound<TEntity>(request.CanonicalName);
    }
}
