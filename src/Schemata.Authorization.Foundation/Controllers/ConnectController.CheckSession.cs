using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Commands;
using Schemata.Authorization.Foundation.Filters;
using Schemata.Common;

namespace Schemata.Authorization.Foundation.Controllers;

public partial class ConnectController
{
    [HttpGet("CheckSession")]
    [CheckSessionFrame]
    public async Task<ContentResult> CheckSession(CancellationToken ct) {
        Response.Headers.CacheControl = "no-store";
        var names      = HttpContext.RequestServices.GetRequiredService<BrowserCookieNames>();
        var session    = HttpContext.RequestServices.GetRequiredService<IOptions<SessionManagementOptions>>();
        var cookieName = names.Get(session.Value.OpStateCookieName);
        var html       = await dispatcher.SendAsync<CheckSessionEndpointRequest, string>(new(cookieName), ct);
        return Content(html, "text/html");
    }
}