using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Schemata.Abstractions;
using Schemata.Abstractions.Exceptions;
using Schemata.Authorization.Foundation.Commands;
using Schemata.Authorization.Foundation.Queries;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Skeleton.Models;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Controllers;

public partial class ConnectController
{
    [HttpGet("Interact")]
    public async Task<IActionResult> Interact([FromQuery] InteractRequest request, CancellationToken ct) {
        var issuer = RequireIssuer();
        var result = await dispatcher.SendAsync<InteractionDetailsQuery, AuthorizationResult>(
            new(request, issuer), ct);
        return await MapResult(result, ct);
    }

    [HttpPost("Interact")]
    public async Task<IActionResult> ApproveInteraction([FromForm] InteractRequest request, CancellationToken ct) {
        switch (request.Action) {
            case InteractionActions.Deny when request.CodeType == TokenTypeUris.Interaction:
                return await DenyInteraction(request, ct);
            case null or InteractionActions.Approve:
                break;
            default:
                throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.INVALID_REQUEST);
        }

        var issuer     = RequireIssuer();
        var browser    = BrowserSessionHost.ReadFrom(HttpContext);
        var hostTicket = await BrowserSessionHost.ReadHostTicketAsync(HttpContext, ct);
        var result = await dispatcher.SendAsync<InteractionApproveRequest, AuthorizationResult>(
            new(request, HttpContext.User, issuer, browser, hostTicket), ct);
        return await MapResult(result, ct);
    }

    [HttpDelete("Interact")]
    public async Task<IActionResult> DenyInteraction([FromQuery] InteractRequest request, CancellationToken ct) {
        var browserState = request.CodeType == TokenTypeUris.Interaction ? BrowserSessionHost.ReadState(HttpContext) : null;
        await dispatcher.SendAsync<InteractionDenyRequest, Unit>(new(request, browserState), ct);
        throw new NoContentException();
    }

    private string RequireIssuer() =>
        options.Value.Issuer ?? throw new InvalidOperationException("Authorization issuer is not configured.");
}