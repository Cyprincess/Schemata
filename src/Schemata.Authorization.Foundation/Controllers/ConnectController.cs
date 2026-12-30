using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Dispatch;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Exceptions;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Filters;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Skeleton.Models;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Controllers;

/// <summary>
///     Hosts OAuth 2.0 and OpenID Connect endpoints under <c>/Connect</c>.
/// </summary>
[NoCacheResponse]
[Route("~/Connect")]
[TypeFilter(typeof(OAuthExceptionFilter))]
public partial class ConnectController(
    IOptions<SchemataAuthorizationOptions> options,
    IAuthorizationSignInService            signIns,
    IRequestDispatcher                    dispatcher,
    AuthorizationJsonProjection           json
) : ControllerBase
{
    private Dictionary<string, List<string?>>? CollectHeaders(bool includeDpop = false) =>
        HttpContext.RequestServices.GetRequiredService<ClientAuthenticationHeaders>().Project(Request.Headers, includeDpop);

    private async Task<IActionResult> MapResult(
        AuthorizationResult result,
        CancellationToken   ct,
        bool                emptyAsNoContent = false,
        bool                userInfo = false,
        bool                pushedAuthorization = false
    ) {
        await BrowserSessionHost.ApplyAsync(result.BrowserOperations, HttpContext, ct);

        if (result.Status == AuthorizationStatus.SignIn && result.Principal is not null) {
            var kind = result.Properties?.ContainsKey(Properties.ResponseType) == true
                ? AuthorizationSignInResponseKind.Callback
                : AuthorizationSignInResponseKind.Token;
            AuthorizationSignInResponse issued;
            try {
                issued = await signIns.IssueAsync(result.Principal, result.Properties, kind, ct);
            } catch (OAuthException error) when (error.SessionState is null && result.SessionState is { } state
                                               && !error.OmitErrorParameters && error.RedirectUri is not null) {
                throw error.WithBrowserOutcome(error.BrowserOperations, state);
            }
            if (issued.Token is not null) {
                return new JsonResult(issued.Token);
            }

            if (issued.Callback is not null) {
                return ResponseModeService.CreateCallback(
                    issued.Callback.RedirectUri,
                    issued.Callback.Parameters,
                    issued.Callback.ResponseMode ?? throw new InvalidOperationException("A callback requires a response mode."));
            }

            throw new NoContentException();
        }

        return result.Status switch {
            AuthorizationStatus.Redirect when !string.IsNullOrWhiteSpace(result.RedirectUri) =>
                Redirect(result.RedirectUri),
            AuthorizationStatus.Content when result.Data is UserInfoJwt jwt =>
                Content(jwt.Value, UserInfoJwt.ContentType),
            AuthorizationStatus.Content when result.Data is LogoutPage page =>
                Content(page.Html, "text/html; charset=utf-8"),
            AuthorizationStatus.Content when result.Data is PushedAuthorizationContent pushed =>
                pushedAuthorization ? new ObjectResult(pushed.Json) { StatusCode = StatusCodes.Status201Created } : new JsonResult(pushed.Json),
            AuthorizationStatus.Content when pushedAuthorization && result.Data is PushedAuthorizationResponse pushed =>
                new ObjectResult(json.Project(pushed, userInfo: false)) { StatusCode = StatusCodes.Status201Created },
            AuthorizationStatus.Content when result.Data is { } data => new JsonResult(json.Project(data, userInfo)),
            AuthorizationStatus.Content when emptyAsNoContent => NoContent(),
            AuthorizationStatus.Content => new JsonResult(null),
            AuthorizationStatus.Challenge => result.Data is string scheme ? Challenge(scheme) : Challenge(),
            var _                         => throw new NoContentException(),
        };
    }
}
