using System;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Schemata.Authorization.Foundation.Authentication;

namespace Schemata.Authorization.Foundation.Filters;

/// <summary>
///     Applies configurable no-store cache headers and clickjacking guards to Authorization MVC
///     results, per
///     <seealso href="https://www.rfc-editor.org/rfc/rfc9700.html#section-4.16">
///         RFC 9700: Best Current Practice for OAuth 2.0 Security §4.16: Clickjacking
///     </seealso>
///     . Preserves any <c>Content-Security-Policy</c> header already set by the host.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class NoCacheResponseAttribute : Attribute, IAlwaysRunResultFilter
{
    private static readonly AuthorizationResponseHeaderOptions Defaults = new();

    #region IAlwaysRunResultFilter Members

    public void OnResultExecuting(ResultExecutingContext context) {
        var headers = context.HttpContext.Response.Headers;
        var configured = context.HttpContext.RequestServices?
            .GetService<IOptions<SchemataAuthorizationOptions>>()?.Value.ResponseHeaders
            ?? Defaults;

        if (configured.CacheControl is { } cacheControl) {
            headers.CacheControl = cacheControl;
        }

        if (configured.Pragma is { } pragma) {
            headers.Pragma = pragma;
        }

        if (configured.XFrameOptions is { } frameOptions) {
            headers.XFrameOptions = frameOptions;
        }

        if (configured.ContentSecurityPolicy is { } csp
         && !headers.ContainsKey(HeaderNames.ContentSecurityPolicy)) {
            headers.ContentSecurityPolicy = csp;
        }
    }

    public void OnResultExecuted(ResultExecutedContext context) { }

    #endregion
}
