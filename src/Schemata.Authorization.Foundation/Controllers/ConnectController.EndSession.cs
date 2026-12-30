using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Schemata.Authorization.Foundation.Commands;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Models;

namespace Schemata.Authorization.Foundation.Controllers;

public partial class ConnectController
{
    [HttpGet("EndSession")]
    public Task<IActionResult> EndSessionGet([FromQuery] EndSessionRequest request, CancellationToken ct) {
        return HandleEndSession(request, ct);
    }

    [HttpPost("EndSession")]
    public Task<IActionResult> EndSessionPost([FromForm] EndSessionRequest request, CancellationToken ct) {
        return HandleEndSession(request, ct);
    }

    private async Task<IActionResult> HandleEndSession(EndSessionRequest request, CancellationToken ct) {
        var browser    = BrowserSessionHost.ReadFrom(HttpContext);
        var hostTicket = await BrowserSessionHost.ReadHostTicketAsync(HttpContext, ct);
        var result = await dispatcher.SendAsync<EndSessionEndpointRequest, AuthorizationResult>(
            new(request, HttpContext.User, browser, hostTicket), ct);

        return await MapResult(result, ct, emptyAsNoContent: true);
    }
}
