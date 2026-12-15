using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Filters;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Tests;

public class OAuthExceptionFilterShould
{
    private static ExceptionContext CreateContext(OAuthException exception) {
        var httpContext  = new DefaultHttpContext();
        var routeData    = new RouteData();
        var actionCtx    = new ActionContext(httpContext, routeData, new());
        var exceptionCtx = new ExceptionContext(actionCtx, new List<IFilterMetadata>()) { Exception = exception };
        return exceptionCtx;
    }

    private static OAuthExceptionFilter CreateFilter(string? issuer) {
        var options = Options.Create(new SchemataAuthorizationOptions { Issuer = issuer });
        return new(options);
    }

    [Fact]
    public void AddsIssToQueryRedirect_WhenIssuerConfigured() {
        var filter = CreateFilter("https://auth.example.com");
        var exception = OAuthException.FromDescription(OAuthErrors.InvalidScope, "scope denied");
                exception.RedirectUri = "https://client.example.com/callback";
        exception.State = "xyz";
        exception.ResponseMode = ResponseModes.Query;
        var ctx = CreateContext(exception);

        filter.OnException(ctx);

        var redirect = Assert.IsType<RedirectResult>(ctx.Result);
        Assert.Contains("iss=https%3A%2F%2Fauth.example.com", redirect.Url);
        Assert.Contains("error=invalid_scope", redirect.Url);
        Assert.Contains("state=xyz", redirect.Url);
        Assert.True(ctx.ExceptionHandled);
    }

    [Fact]
    public void AddsIssToFragmentRedirect_WhenIssuerConfigured() {
        var filter = CreateFilter("https://auth.example.com");
        var exception = OAuthException.FromDescription(OAuthErrors.AccessDenied, "denied");
                exception.RedirectUri = "https://client.example.com/callback";
        exception.ResponseMode = ResponseModes.Fragment;
        var ctx = CreateContext(exception);

        filter.OnException(ctx);

        var redirect = Assert.IsType<RedirectResult>(ctx.Result);
        Assert.Contains("#", redirect.Url);
        Assert.Contains("iss=https%3A%2F%2Fauth.example.com", redirect.Url);
    }

    [Fact]
    public void OmitsIss_WhenIssuerNotConfigured() {
        var filter = CreateFilter(null);
        var exception = OAuthException.FromDescription(OAuthErrors.InvalidScope, "scope denied");
                exception.RedirectUri = "https://client.example.com/callback";
        exception.ResponseMode = ResponseModes.Query;
        var ctx = CreateContext(exception);

        filter.OnException(ctx);

        var redirect = Assert.IsType<RedirectResult>(ctx.Result);
        Assert.DoesNotContain("iss=", redirect.Url);
    }

    [Fact]
    public void Redirect_Without_A_Validated_Mode_Does_Not_Fall_Back_To_Query() {
        var filter = CreateFilter("https://auth.example.com");
        var exception = OAuthException.FromDescription(OAuthErrors.AccessDenied, "denied");
        exception.RedirectUri = "https://client.example.com/callback";
        var ctx = CreateContext(exception);

        filter.OnException(ctx);

        var json = Assert.IsType<JsonResult>(ctx.Result);
        Assert.Equal(exception.Code, json.StatusCode);
        Assert.True(ctx.ExceptionHandled);
    }

    [Fact]
    public void KeepsJsonResponse_WhenNoRedirectUri() {
        var filter    = CreateFilter("https://auth.example.com");
        var exception = OAuthException.FromDescription(OAuthErrors.InvalidClient, "bad client");
        var ctx       = CreateContext(exception);

        filter.OnException(ctx);

        var json = Assert.IsType<JsonResult>(ctx.Result);
        Assert.Equal(exception.Code, json.StatusCode);
    }

    [Fact]
    public void Emits_A_Parameter_Free_Status_When_Marked() {
        var filter    = CreateFilter("https://auth.example.com");
        var exception = OAuthException.FromDescription(OAuthErrors.InvalidRequest, "unsupported response_mode");
        exception.OmitErrorParameters = true;
        var ctx = CreateContext(exception);

        filter.OnException(ctx);

        var status = Assert.IsType<StatusCodeResult>(ctx.Result);
        Assert.Equal(400, status.StatusCode);
        Assert.True(ctx.ExceptionHandled);
    }

    [Fact]
    public void Keeps_Exception_Headers_On_A_Parameter_Free_Response() {
        var filter    = CreateFilter("https://auth.example.com");
        var exception = OAuthException.FromDescription(OAuthErrors.InvalidRequest, "unsupported response_mode");
        exception.OmitErrorParameters = true;
        exception.Headers = new Dictionary<string, string> { [Headers.DpopNonce] = "nonce-2" };
        var ctx = CreateContext(exception);

        filter.OnException(ctx);

        Assert.IsType<StatusCodeResult>(ctx.Result);
        Assert.Equal("nonce-2", ctx.HttpContext.Response.Headers[Headers.DpopNonce].ToString());
    }

    [Fact]
    public void Attaches_Exception_Headers_To_Rendered_Response() {
        var filter    = CreateFilter("https://auth.example.com");
        var exception = OAuthException.FromDescription(OAuthErrors.UseDpopNonce, "nonce required");
        exception.Headers = new Dictionary<string, string> { [Headers.DpopNonce] = "nonce-1" };
        var ctx = CreateContext(exception);

        filter.OnException(ctx);

        Assert.IsType<JsonResult>(ctx.Result);
        Assert.Equal("nonce-1", ctx.HttpContext.Response.Headers[Headers.DpopNonce].ToString());
    }

    [Fact]
    public void Ignores_NonOAuthException() {
        var filter = CreateFilter("https://auth.example.com");
        var ctx    = CreateContext(null!);
        ctx.Exception = new InvalidOperationException("boom");

        filter.OnException(ctx);

        Assert.Null(ctx.Result);
        Assert.False(ctx.ExceptionHandled);
    }
}
