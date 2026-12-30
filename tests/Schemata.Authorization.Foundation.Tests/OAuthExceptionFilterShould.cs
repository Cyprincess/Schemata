using System;
using System.Web;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Dispatch;
using Schemata.Authorization.Foundation.Filters;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

public class OAuthExceptionFilterShould
{
    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"unexpected\":1}")]
    public void Reject_Malformed_Unit_Endpoint_Replies(string json) {
        var revoke = new RevokeEndpointRequestCodec(new ClientAuthenticationHeaders([]));
        var deny = new InteractionDenyRequestCodec();
        var unit = Schemata.Abstractions.Unit.Value;
        Assert.Equal("{}", revoke.EncodeResponse(unit).GetRawText());
        Assert.Equal("{}", deny.EncodeResponse(unit).GetRawText());
        using var malformed = JsonDocument.Parse(json);
        Assert.Throws<InvalidDataException>(() => revoke.DecodeResponse(malformed.RootElement));
        Assert.Throws<InvalidDataException>(() => deny.DecodeResponse(malformed.RootElement));
    }

    [Fact]
    public async Task Remote_Error_Retains_Public_Headers_And_Bare_Status() {
        var error = OAuthException.FromDescription(OAuthErrors.InvalidRequest, "unsupported mode");
        error.ErrorUri = "https://auth.example.com/errors/mode";
        error.OmitErrorParameters = true;
        error.Headers = new Dictionary<string, string> { [Headers.DpopNonce] = "next", ["X-Internal"] = "private" };
        var codec = new OAuthFailureCodec();
        var wire = Assert.IsType<RequestFailure>(codec.Encode(error));
        Assert.Equal(RequestFailureKinds.Domain, wire.Kind);
        var decoded = Assert.IsType<OAuthException>(codec.Decode(wire));
        Assert.Equal(error.ErrorUri, decoded.ErrorUri);
        Assert.Equal("unsupported mode", decoded.Message);
        var context = CreateContext(decoded);
        await CreateFilter(null).OnExceptionAsync(context);
        Assert.Equal(400, Assert.IsType<StatusCodeResult>(context.Result).StatusCode);
        Assert.Equal("next", context.HttpContext.Response.Headers[Headers.DpopNonce].ToString());
        Assert.False(context.HttpContext.Response.Headers.ContainsKey("X-Internal"));
    }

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
    public async Task AddsIssToQueryRedirect_WhenIssuerConfigured() {
        var filter = CreateFilter("https://auth.example.com");
        var exception = OAuthException.FromDescription(OAuthErrors.InvalidScope, "scope denied");
        exception.RedirectUri = "https://client.example.com/callback";
        exception.State = "xyz";
        exception.ResponseMode = ResponseModes.Query;
        var ctx = CreateContext(exception);

        await filter.OnExceptionAsync(ctx);

        var redirect = Assert.IsType<RedirectResult>(ctx.Result);
        Assert.Contains("iss=https%3A%2F%2Fauth.example.com", redirect.Url);
        Assert.Contains("error=invalid_scope", redirect.Url);
        Assert.Contains("state=xyz", redirect.Url);
        Assert.True(ctx.ExceptionHandled);
    }

    [Fact]
    public async Task AddsIssToFragmentRedirect_WhenIssuerConfigured() {
        var filter = CreateFilter("https://auth.example.com");
        var exception = OAuthException.FromDescription(OAuthErrors.AccessDenied, "denied");
        exception.RedirectUri = "https://client.example.com/callback";
        exception.ResponseMode = ResponseModes.Fragment;
        var ctx = CreateContext(exception);

        await filter.OnExceptionAsync(ctx);

        var redirect = Assert.IsType<RedirectResult>(ctx.Result);
        var location = new Uri(redirect.Url);
        Assert.Equal("https://client.example.com/callback", location.GetLeftPart(UriPartial.Path));
        Assert.Empty(location.Query);
        var fields = HttpUtility.ParseQueryString(location.Fragment.TrimStart('#'));
        Assert.Equal("https://auth.example.com", fields["iss"]);
        Assert.Equal("access_denied", fields["error"]);
        Assert.Equal("denied", fields["error_description"]);
        Assert.True(ctx.ExceptionHandled);
    }

    [Fact]
    public async Task OmitsIss_WhenIssuerNotConfigured() {
        var filter = CreateFilter(null);
        var exception = OAuthException.FromDescription(OAuthErrors.InvalidScope, "scope denied");
        exception.RedirectUri = "https://client.example.com/callback";
        exception.ResponseMode = ResponseModes.Query;
        var ctx = CreateContext(exception);

        await filter.OnExceptionAsync(ctx);

        var redirect = Assert.IsType<RedirectResult>(ctx.Result);
        Assert.DoesNotContain("iss=", redirect.Url);
    }

    [Fact]
    public async Task Redirect_Without_A_Validated_Mode_Does_Not_Fall_Back_To_Query() {
        var filter = CreateFilter("https://auth.example.com");
        var exception = OAuthException.FromDescription(OAuthErrors.AccessDenied, "denied");
        exception.RedirectUri = "https://client.example.com/callback";
        var ctx = CreateContext(exception);

        await filter.OnExceptionAsync(ctx);

        var json = Assert.IsType<JsonResult>(ctx.Result);
        Assert.Equal(exception.Code, json.StatusCode);
        Assert.True(ctx.ExceptionHandled);
    }

    [Fact]
    public async Task KeepsJsonResponse_WhenNoRedirectUri() {
        var filter    = CreateFilter("https://auth.example.com");
        var exception = OAuthException.FromDescription(OAuthErrors.InvalidClient, "bad client");
        var ctx       = CreateContext(exception);

        await filter.OnExceptionAsync(ctx);

        var json = Assert.IsType<JsonResult>(ctx.Result);
        Assert.Equal(exception.Code, json.StatusCode);
    }

    [Fact]
    public async Task Emits_A_Parameter_Free_Status_When_Marked() {
        var filter    = CreateFilter("https://auth.example.com");
        var exception = OAuthException.FromDescription(OAuthErrors.InvalidRequest, "unsupported response_mode");
        exception.OmitErrorParameters = true;
        var ctx = CreateContext(exception);

        await filter.OnExceptionAsync(ctx);

        var status = Assert.IsType<StatusCodeResult>(ctx.Result);
        Assert.Equal(400, status.StatusCode);
        Assert.True(ctx.ExceptionHandled);
    }

    [Fact]
    public async Task Keeps_Exception_Headers_On_A_Parameter_Free_Response() {
        var filter    = CreateFilter("https://auth.example.com");
        var exception = OAuthException.FromDescription(OAuthErrors.InvalidRequest, "unsupported response_mode");
        exception.OmitErrorParameters = true;
        exception.Headers = new Dictionary<string, string> { [Headers.DpopNonce] = "nonce-2" };
        var ctx = CreateContext(exception);

        await filter.OnExceptionAsync(ctx);

        Assert.IsType<StatusCodeResult>(ctx.Result);
        Assert.Equal("nonce-2", ctx.HttpContext.Response.Headers[Headers.DpopNonce].ToString());
    }

    [Fact]
    public async Task Attaches_Exception_Headers_To_Rendered_Response() {
        var filter    = CreateFilter("https://auth.example.com");
        var exception = OAuthException.FromDescription(OAuthErrors.UseDpopNonce, "nonce required");
        exception.Headers = new Dictionary<string, string> { [Headers.DpopNonce] = "nonce-1" };
        var ctx = CreateContext(exception);

        await filter.OnExceptionAsync(ctx);

        Assert.IsType<JsonResult>(ctx.Result);
        Assert.Equal("nonce-1", ctx.HttpContext.Response.Headers[Headers.DpopNonce].ToString());
    }

    [Fact]
    public async Task Ignores_NonOAuthException() {
        var filter = CreateFilter("https://auth.example.com");
        var ctx    = CreateContext(null!);
        ctx.Exception = new InvalidOperationException("boom");

        await filter.OnExceptionAsync(ctx);

        Assert.Null(ctx.Result);
        Assert.False(ctx.ExceptionHandled);
    }
}
