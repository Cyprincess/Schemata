using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Dispatch;

namespace Schemata.Authorization.Foundation.Commands;

public sealed record AuthorizeEndpointRequest(
    AuthorizeRequest    Request,
    ClaimsPrincipal?    Principal,
    BrowserSession?     Browser        = null,
    HostTicketEvidence? HostTicket      = null
) : ICommand<AuthorizationResult>, IEndpointRequest<AuthorizeEndpoint, AuthorizationResult>, IRequestPrincipal
{
    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; } = Principal;

    public Task<AuthorizationResult> ExecuteAsync(AuthorizeEndpoint endpoint, AdviceContext context, CancellationToken ct) {
        if (Principal is not { } principal) {
            return Task.FromResult(AuthorizationResult.Challenge());
        }

        return BrowserSessionHost.ExecuteWithBrowserAsync(
            Browser,
            HostTicket,
            (browser, token) => endpoint.AuthorizeAsync(Request, principal, context, token, browser),
            ct);
    }
}
