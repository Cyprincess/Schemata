using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Skeleton.Errors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Abstractions.Globalization;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Services;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Filters;

/// <summary>Converts OAuth exceptions into redirect callbacks, JSON error responses, or bare status codes.</summary>
public sealed class OAuthExceptionFilter(
    IOptions<SchemataAuthorizationOptions> options,
    IAuthorizationResponseContext?         responseContext = null
) : IExceptionFilter
{
    #region IExceptionFilter Members

    public void OnException(ExceptionContext context) {
        if (context.Exception is not OAuthException oauth) return;

        // RFC 9449 §8/§9: a nonce challenge only reaches the client through the rendered
        // response's DPoP-Nonce header, so header state attached by the thrower rides
        // both the redirect and the JSON transports.
        if (oauth.Headers is { Count: > 0 }) {
            foreach (var pair in oauth.Headers) {
                context.HttpContext.Response.Headers[pair.Key] = pair.Value;
            }
        }

        if (oauth.OmitErrorParameters || oauth is not { RedirectUri: { } redirectUri, ResponseMode: { } responseMode }) {
            // RFC 6749 §5.2 challenges the scheme presented for header-based client authentication.
            var responseHeaders = context.HttpContext.Response.Headers;
            if (oauth is { Code: (int)HttpStatusCode.Unauthorized, Status: OAuthErrors.InvalidClient }
                && responseHeaders.WWWAuthenticate.Count == 0
                && context.HttpContext.Request.Headers.Authorization.Any(value =>
                       string.Equals(value, Schemes.Basic, StringComparison.OrdinalIgnoreCase)
                       || value?.StartsWith(Schemes.Basic + " ", StringComparison.OrdinalIgnoreCase) == true)) {
                responseHeaders.WWWAuthenticate = Schemes.Basic;
            }

            if (oauth.OmitErrorParameters) {
                context.Result = new StatusCodeResult(oauth.Code);
            } else {
                var locale = AcceptLanguageParser.Parse(context.HttpContext.Request.Headers.AcceptLanguage)?.Name;
                context.Result
                    = new JsonResult(oauth.CreateErrorResponse(context.HttpContext.TraceIdentifier, locale: locale)) {
                        StatusCode = oauth.Code,
                    };
            }

            context.ExceptionHandled = true;

            return;
        }

        var response = (OAuthErrorResponse)oauth.CreateErrorResponse()!;
        var parameters = new Dictionary<string, string?> {
            [Parameters.Error]            = response.Error,
            [Parameters.ErrorDescription] = response.ErrorDescription,
            [Parameters.ErrorUri]         = response.ErrorUri,
            [Parameters.State]            = oauth.State,
        };

        if (!string.IsNullOrWhiteSpace(options.Value.Issuer)) {
            parameters[Claims.Issuer] = options.Value.Issuer;
        }

        if ((oauth.SessionState ?? responseContext?.SessionState) is { Length: > 0 } sessionState) {
            parameters[Parameters.SessionState] = sessionState;
        }


        context.Result = ResponseModeService.CreateCallback(redirectUri, parameters, responseMode);

        context.ExceptionHandled = true;
    }

    #endregion
}
