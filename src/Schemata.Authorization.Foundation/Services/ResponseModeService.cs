using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Services;

/// <summary>
///     Resolves and builds authorization response callbacks.
///     Supports three modes:
///     <list type="bullet">
///         <item>
///             <description><c>query</c> — parameters appended to the redirect URI query string.</description>
///         </item>
///         <item>
///             <description>
///                 <c>fragment</c> — parameters appended as a URI fragment (used when tokens are returned in the
///                 front channel).
///             </description>
///         </item>
///         <item>
///             <description>
///                 <c>form_post</c> — HTML page with an auto-submitting form (more secure, avoids Referer
///                 leakage).
///             </description>
///         </item>
///     </list>
///     per
///     <seealso href="https://openid.net/specs/oauth-v2-multiple-response-types-1_0.html">
///         OAuth 2.0 Multiple Response Type
///         Encoding Practices 1.0
///     </seealso>
///     .
/// </summary>
public static class ResponseModeService
{
    /// <summary>
    ///     Resolves the response_mode from the explicit value or infers it
    ///     from the response_type.  When response_type includes <c>token</c>
    ///     or <c>id_token</c>, <c>fragment</c> is used; otherwise <c>query</c>.
    /// </summary>
    /// <param name="responseMode">Explicit response_mode value, or null to infer.</param>
    /// <param name="responseType">The response_type value used for inference.</param>
    public static string ResolveMode(string? responseMode, string? responseType) {
        if (!string.IsNullOrWhiteSpace(responseMode)) {
            return responseMode;
        }

        if (string.IsNullOrWhiteSpace(responseType)) {
            return ResponseModes.Query;
        }

        var types = responseType.AsSpan();
        foreach (var component in types.Split(' ')) {
            var value = types[component];
            if (value.SequenceEqual(ResponseTypes.Token) || value.SequenceEqual(ResponseTypes.IdToken)) {
                return ResponseModes.Fragment;
            }
        }

        return ResponseModes.Query;
    }

    /// <summary>
    ///     Resolves the effective response mode for a request that already passed redirect validation.
    ///     An omitted mode uses the response-type default. An empty allow-list allows all built-in modes.
    /// </summary>
    /// <param name="responseMode">Explicit response_mode value, or null to infer.</param>
    /// <param name="responseType">The response_type value used for inference.</param>
    /// <param name="allowedModes">The server's allowed response modes.</param>
    /// <returns>The explicit allowed mode or allowed response-type default; otherwise null.</returns>
    public static string? ResolveAllowedMode(
        string?                   responseMode,
        string?                   responseType,
        IReadOnlySet<string>      allowedModes
    ) {
        var mode = ResolveMode(responseMode, responseType);
        return IsSupported(mode) && (allowedModes.Count == 0 || allowedModes.Contains(mode)) ? mode : null;
    }

    internal static bool IsSupported([NotNullWhen(true)] string? mode) {
        return mode is ResponseModes.Query or ResponseModes.Fragment or ResponseModes.FormPost;
    }

    /// <summary>
    ///     Creates an <see cref="IActionResult" /> that delivers the authorization
    ///     response to the redirect URI using the specified mode.
    /// </summary>
    /// <param name="redirectUri">The validated redirect URI.</param>
    /// <param name="parameters">Response parameters (code, token, state, etc.).</param>
    /// <param name="responseMode">The delivery mode: "query", "fragment", or "form_post".</param>
    public static IActionResult CreateCallback(
        string                      redirectUri,
        Dictionary<string, string?> parameters,
        string                      responseMode
    ) {
        return responseMode switch {
            ResponseModes.Query    => CreateQueryRedirect(redirectUri, parameters),
            ResponseModes.Fragment => CreateFragmentRedirect(redirectUri, parameters),
            ResponseModes.FormPost => CreateFormPost(redirectUri, parameters),
            // The renderer handles resolved, supported modes only: an unknown mode reaching this
            // point is an unvalidated pipeline path, never a silent query-encoding guess.
            var unsupported => throw new InvalidOperationException(
                $"The response mode '{unsupported}' is not a supported authorization response encoding."),
        };
    }

    private static IActionResult CreateQueryRedirect(string redirectUri, Dictionary<string, string?> parameters) {
        var separator = redirectUri.Contains('?') ? '&' : '?';
        var query = string.Join("&", parameters.Where(p => p.Value is not null)
                                               .Select(p => $"{
                                                   Uri.EscapeDataString(p.Key)
                                               }={
                                                   Uri.EscapeDataString(p.Value!)
                                               }"));
        return new RedirectResult($"{redirectUri}{separator}{query}");
    }

    private static IActionResult CreateFragmentRedirect(string redirectUri, Dictionary<string, string?> parameters) {
        var fragment = string.Join("&", parameters.Where(p => p.Value is not null)
                                                  .Select(p => $"{
                                                      Uri.EscapeDataString(p.Key)
                                                  }={
                                                      Uri.EscapeDataString(p.Value!)
                                                  }"));
        return new RedirectResult($"{redirectUri}#{fragment}");
    }

    private static IActionResult CreateFormPost(string redirectUri, Dictionary<string, string?> parameters) {
        var fields = string.Join(
            "\n",
            parameters.Where(p => p.Value is not null)
                      .Select(p => $"<input type=\"hidden\" name=\"{
                          WebUtility.HtmlEncode(p.Key)
                      }\" value=\"{
                          WebUtility.HtmlEncode(p.Value!)
                      }\" />"));

        var html = $@"<!DOCTYPE html>
<html><head><title>Submit</title></head>
<body onload=""document.forms[0].submit()"">
<form method=""post"" action=""{
    WebUtility.HtmlEncode(redirectUri)
}"">
{
    fields
}
<noscript><button type=""submit"">Continue</button></noscript>
</form></body></html>";

        return new ContentResult { Content = html, ContentType = MediaTypeNames.Text.Html, StatusCode = 200 };
    }
}
