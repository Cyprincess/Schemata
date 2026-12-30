using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Filters;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Exceptions;
using Xunit;

namespace Schemata.Authorization.Foundation.Tests;

public sealed class SessionStateRedirectShould
{
    [Fact]
    public async Task Carry_Session_State_Into_A_Redirect_Error_Response() {
        var http      = new DefaultHttpContext();
        var action    = new ActionContext(http, new(), new());
        var exception = OAuthException.FromDescription(AuthorizationConstants.OAuthErrors.InvalidRequest, "invalid request");
        exception.RedirectUri  = "https://client.example/callback";
        exception.ResponseMode = AuthorizationConstants.ResponseModes.Query;
        var context = new ExceptionContext(action, new List<IFilterMetadata>()) { Exception = exception };
        var responseContext = new AuthorizationResponseContext { SessionState = "session-value.salt" };
        var filter = new OAuthExceptionFilter(Options.Create(new SchemataAuthorizationOptions()), responseContext);

        await filter.OnExceptionAsync(context);

        var redirect = Assert.IsType<RedirectResult>(context.Result);
        Assert.Contains("session_state=session-value.salt", redirect.Url, StringComparison.Ordinal);
        Assert.Contains("error=invalid_request", redirect.Url, StringComparison.Ordinal);
        Assert.True(context.ExceptionHandled);
    }

    [Fact]
    public async Task Carry_Explicit_Exception_Session_State_Into_Redirect_Without_Response_Context() {
        var http   = new DefaultHttpContext();
        var action = new ActionContext(http, new(), new());
        var authz  = new AuthorizeContext<SchemataApplication> {
            ResponseMode = AuthorizationConstants.ResponseModes.Query,
            SessionState = "direct-session.salt",
            RedirectUri  = "https://client.example/callback",
            State        = "s1",
        };
        var exception = OAuthException
            .FromDescription(AuthorizationConstants.OAuthErrors.AccessDenied, "denied")
            .WithCallback(authz);
        var context = new ExceptionContext(action, new List<IFilterMetadata>()) { Exception = exception };
        var filter  = new OAuthExceptionFilter(Options.Create(new SchemataAuthorizationOptions()));

        await filter.OnExceptionAsync(context);

        var redirect = Assert.IsType<RedirectResult>(context.Result);
        Assert.Contains("session_state=direct-session.salt", redirect.Url, StringComparison.Ordinal);
        Assert.Contains("state=s1", redirect.Url, StringComparison.Ordinal);
        Assert.True(context.ExceptionHandled);
    }
}
