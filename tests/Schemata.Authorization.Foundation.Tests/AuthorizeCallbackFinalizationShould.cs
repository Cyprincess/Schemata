using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Skeleton.Managers;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

public class AuthorizeCallbackFinalizationShould
{
    private const string Callback = "https://localhost/callback";
    private const string State = "the-state";

    [Theory]
    [InlineData(null, ResponseModes.FormPost)]
    [InlineData("jwt", null)]
    public async Task Reject_An_Unavailable_Response_Mode_Without_Capturing_Callback_Facts(
        string? requestedMode, string? allowedMode
    ) {
        var (advisor, authz) = Create(ResponseTypes.Code, requestedMode, allowedMode);

        var error = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(new AdviceContext(null!), authz));

        Assert.Equal(OAuthErrors.InvalidRequest, error.Status);
        Assert.Equal(400, error.Code);
        Assert.True(error.OmitErrorParameters);
        Assert.Null(authz.RedirectUri);
        Assert.Null(authz.State);
        Assert.Null(authz.ResponseMode);
    }

    [Theory]
    [InlineData("code id_token", OAuthErrors.UnauthorizedClient)]
    [InlineData("code token", OAuthErrors.UnsupportedResponseType)]
    public async Task Capture_The_Fragment_Callback_Before_Rejecting_The_Response_Type(string responseType, string status) {
        var (advisor, authz) = Create(responseType);

        var error = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(new AdviceContext(null!), authz));

        Assert.Equal(status, error.Status);
        Assert.False(error.OmitErrorParameters);
        Assert.Equal(Callback, authz.RedirectUri);
        Assert.Equal(State, authz.State);
        Assert.Equal(ResponseModes.Fragment, authz.ResponseMode);
    }

    [Fact]
    public async Task Reject_An_Unregistered_Redirect_Without_Capturing_Callback_Facts() {
        var (advisor, authz) = Create(ResponseTypes.Code);
        authz.Request!.RedirectUri = "https://evil.example/cb";

        var error = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(new AdviceContext(null!), authz));

        Assert.Equal(AuthorizationResources.INVALID_REDIRECT_URI, error.ResourceKey);
        Assert.Null(error.RedirectUri);
        Assert.Null(authz.RedirectUri);
        Assert.Null(authz.State);
        Assert.Null(authz.ResponseMode);
    }

    [Fact]
    public async Task Capture_Validated_Callback_Facts_Independently_Of_The_Mutable_Request() {
        var (advisor, authz) = Create(ResponseTypes.Code);
        Assert.Equal(AdviseResult.Continue, await advisor.AdviseAsync(new AdviceContext(null!), authz));

        authz.Request!.RedirectUri = "https://elsewhere.example/cb";
        authz.Request.State = "mutated-state";
        authz.Request.ResponseMode = ResponseModes.Fragment;

        Assert.Equal(Callback, authz.RedirectUri);
        Assert.Equal(State, authz.State);
        Assert.Equal(ResponseModes.Query, authz.ResponseMode);
    }

    [Fact]
    public void Renderer_Rejects_An_Unresolved_Mode_Instead_Of_Guessing_Query() {
        Assert.Throws<InvalidOperationException>(
            () => ResponseModeService.CreateCallback(Callback, [], "carrier-pigeon"));
    }

    private static (AdviceAuthorizeClientAndRedirect<SchemataApplication>, AuthorizeContext<SchemataApplication>) Create(
        string responseType, string? requestedMode = null, string? allowedMode = null
    ) {
        var app = new SchemataApplication { ClientId = "callback-client" };
        var apps = new Mock<IApplicationManager<SchemataApplication>>();
        apps.Setup(m => m.FindByClientIdAsync("callback-client", It.IsAny<CancellationToken>())).ReturnsAsync(app);
        apps.Setup(m => m.ValidateRedirectUriAsync(app, Callback, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        apps.Setup(m => m.HasResponseTypeAsync(app, ResponseTypes.Code, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var options = new SchemataAuthorizationOptions {
            AllowedResponseTypes = { ResponseTypes.Code, "code id_token", ResponseTypes.IdToken },
        };
        if (allowedMode is not null) {
            options.AllowedResponseModes.Clear();
            options.AllowedResponseModes.Add(allowedMode);
        }
        return (new(apps.Object, Options.Create(options)), new() {
            Request = new() {
                ClientId = "callback-client", RedirectUri = Callback, State = State,
                ResponseType = responseType, ResponseMode = requestedMode,
            },
        });
    }
}
