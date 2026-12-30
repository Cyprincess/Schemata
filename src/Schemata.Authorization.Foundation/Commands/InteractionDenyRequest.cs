using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Dispatch;

using Schemata.Abstractions.Advisors;
namespace Schemata.Authorization.Foundation.Commands;

public sealed record InteractionDenyRequest(
    InteractRequest Request,
    string?         BrowserState = null
) : ICommand<Unit>, IEndpointRequest<InteractionEndpoint, Unit>, IRequestPrincipal
{
    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }

    public async Task<Unit> ExecuteAsync(InteractionEndpoint endpoint, AdviceContext context, CancellationToken ct) {
        await endpoint.DenyAsync(Request, context, ct, BrowserState);
        return Unit.Value;
    }
}
