using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Errors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Authorization.Tests;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public class ResourceOwnerPasswordHandlerShould
{
    private const string Password = "user-password-DO-NOT-LEAK";

    [Fact]
    public async Task Authenticated_Client_And_User_Receive_Bearer_Sign_In() {
        var principal = Principal();
        var host = CreateHandler(principal);
        var request = Request();

        var result = await host.handler.HandleAsync(request, null, null, new AdviceContext(host.services), CancellationToken.None);

        Assert.Equal(AuthorizationStatus.SignIn, result.Status);
        var identity = Assert.Single(result.Principal!.Identities);
        Assert.Equal(SchemataAuthorizationSchemes.Bearer, identity.AuthenticationType);
        Assert.Equal("users/alice", Assert.Single(result.Principal.Claims, claim => claim.Type == IdentityClaims.Subject).Value);
        Assert.Equal("password-client", Assert.Single(result.Principal.Claims, claim => claim.Type == Claims.ClientId).Value);
        Assert.Equal(GrantTypes.Password, result.Properties![Properties.GrantType]);
        Assert.Equal("api", result.Properties[Properties.Scope]);
        Assert.DoesNotContain(result.Properties.Values, value => value?.Contains(Password, StringComparison.Ordinal) == true);
        host.validator.Verify(value => value.ValidateAsync(host.application, "alice", Password, CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task Public_Client_May_Use_The_Historical_Grant() {
        var application = Application();
        application.ApplicationType = ApplicationTypes.Native;
        var host = CreateHandler(Principal(), application, authenticated: false);

        var result = await host.handler.HandleAsync(Request(), null, null, new AdviceContext(host.services), CancellationToken.None);

        Assert.Equal(AuthorizationStatus.SignIn, result.Status);
    }

    [Fact]
    public async Task Confidential_Client_Requires_A_Verified_Credential() {
        var host = CreateHandler(Principal(), authenticated: false);

        var error = await Assert.ThrowsAsync<OAuthException>(() => host.handler.HandleAsync(
            Request(), null, null, new AdviceContext(host.services), CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidClient, error.Status);
        host.validator.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Invalid_Client_Credentials_Are_Rejected_Before_User_Validation() {
        var host = CreateHandler(Principal(), authFails: true);

        var error = await Assert.ThrowsAsync<OAuthException>(() => host.handler.HandleAsync(
            Request(), null, null, new AdviceContext(host.services), CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidClient, error.Status);
        host.validator.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Missing_Validator_Fails_Closed() {
        var host = CreateHandler(Principal(), registerValidator: false);

        var error = await Assert.ThrowsAsync<OAuthException>(() => host.handler.HandleAsync(
            Request(), null, null, new AdviceContext(host.services), CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidGrant, error.Status);
    }

    [Fact]
    public async Task Validator_Rejection_Fails_Closed() {
        var host = CreateHandler(null);

        var error = await Assert.ThrowsAsync<OAuthException>(() => host.handler.HandleAsync(
            Request(), null, null, new AdviceContext(host.services), CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidGrant, error.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Early_Handled_Token_Result_Cannot_Bypass_User_Validation(bool registerValidator) {
        var host = CreateHandler(null, registerValidator: registerValidator, handleEarly: true);
        using var services = host.services;

        var error = await Assert.ThrowsAsync<OAuthException>(() => host.handler.HandleAsync(
            Request(), null, null, new AdviceContext(services), CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidGrant, error.Status);
    }

    [Theory]
    [InlineData(null, Password, "username")]
    [InlineData("alice", null, "password")]
    [InlineData("alice\r\nadmin", Password, "username")]
    [InlineData("alice", "bad\rpassword", "password")]
    public async Task Malformed_Legacy_Credential_Grammar_Is_An_Invalid_Request(
        string? username,
        string? password,
        string parameter
    ) {
        var host = CreateHandler(Principal());
        var request = Request();
        request.Username = username;
        request.Password = password;

        var error = await Assert.ThrowsAsync<OAuthException>(() => host.handler.HandleAsync(
            request, null, null, new AdviceContext(host.services), CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidRequest, error.Status);
        var detail = Assert.IsType<ErrorInfoDetail>(Assert.Single(error.Details!));
        var metadata = Assert.IsType<Dictionary<string, string>>(detail.Metadata);
        Assert.Equal(parameter, metadata["value"]);
        host.client.VerifyNoOtherCalls();
        host.validator.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Empty_Grammar_Values_Are_Left_To_The_Validator() {
        var host = CreateHandler(Principal(), username: string.Empty, password: string.Empty);
        var request = Request();
        request.Username = string.Empty;
        request.Password = string.Empty;

        var result = await host.handler.HandleAsync(request, null, null, new AdviceContext(host.services), CancellationToken.None);

        Assert.Equal(AuthorizationStatus.SignIn, result.Status);
        host.validator.Verify(value => value.ValidateAsync(host.application, string.Empty, string.Empty, CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task Client_Without_Password_Grant_Metadata_Is_Rejected() {
        var application = Application();
        application.GrantTypes = [GrantTypes.ClientCredentials];
        var host = CreateHandler(Principal(), application);

        var error = await Assert.ThrowsAsync<OAuthException>(() => host.handler.HandleAsync(
            Request(), null, null, new AdviceContext(host.services), CancellationToken.None));

        Assert.Equal(OAuthErrors.UnauthorizedClient, error.Status);
        host.validator.VerifyNoOtherCalls();
    }

    private static TokenRequest Request() {
        return new() {
            GrantType = GrantTypes.Password,
            ClientId = "password-client",
            ClientSecret = "client-secret",
            Username = "alice",
            Password = Password,
            Scope = "api",
        };
    }

    private static SchemataApplication Application() {
        return new() {
            Uid = Guid.NewGuid(),
            Name = "password-client",
            CanonicalName = "applications/password-client",
            ClientId = "password-client",
            GrantTypes = [GrantTypes.Password],
            Permissions = [],
        };
    }

    private static ClaimsPrincipal Principal() {
        return new(new ClaimsIdentity([
            new Claim(IdentityClaims.Subject, "users/alice"),
            new Claim(IdentityClaims.PreferredUsername, "alice"),
        ], "Identity.Application"));
    }

    private static (
        ResourceOwnerPasswordHandler<SchemataApplication> handler,
        SchemataApplication application,
        Mock<IClientAuthenticationService<SchemataApplication>> client,
        Mock<IResourceOwnerPasswordValidator> validator,
        ServiceProvider services
    ) CreateHandler(
        ClaimsPrincipal? principal,
        SchemataApplication? application = null,
        bool authFails = false,
        bool authenticated = true,
        bool registerValidator = true,
        string username = "alice",
        string password = Password,
        bool handleEarly = false
    ) {
        application ??= Application();
        var client = new Mock<IClientAuthenticationService<SchemataApplication>>(MockBehavior.Strict);
        if (authFails) {
            client.Setup(value => value.AuthenticateAsync(
                    It.IsAny<Dictionary<string, List<string?>>?>(),
                    It.IsAny<Dictionary<string, List<string?>>?>(),
                    It.IsAny<Dictionary<string, List<string?>>?>(),
                    It.IsAny<CancellationToken>(),
                    It.IsAny<string?>()))
                .ThrowsAsync(OAuthException.FromDescription(OAuthErrors.InvalidClient, "invalid client"));
        } else {
            client.Setup(value => value.AuthenticateAsync(
                    It.IsAny<Dictionary<string, List<string?>>?>(),
                    It.IsAny<Dictionary<string, List<string?>>?>(),
                    It.IsAny<Dictionary<string, List<string?>>?>(),
                    It.IsAny<CancellationToken>(),
                    It.IsAny<string?>()))
                .ReturnsAsync(new ClientAuthenticationResult<SchemataApplication> {
                    Application = application,
                    Method = authenticated ? ClientAuthMethods.ClientSecretPost : ClientAuthMethods.None,
                    Authenticated = authenticated,
                });
        }

        var manager = new Mock<IApplicationManager<SchemataApplication>>(MockBehavior.Strict);
        manager.SetupTypedMetadata();
        var validator = new Mock<IResourceOwnerPasswordValidator>(MockBehavior.Strict);
        var services = new ServiceCollection();
        services.AddSingleton(manager.Object);
        if (registerValidator) {
            validator.Setup(value => value.ValidateAsync(application, username, password, CancellationToken.None))
                     .ReturnsAsync(principal);
            services.AddSingleton(validator.Object);
        }
        services.TryAddEnumerable(ServiceDescriptor.Scoped<
            ITokenRequestAdvisor<SchemataApplication>, AdviceRequestGrantPermission<SchemataApplication>>());
        if (handleEarly) {
            services.AddScoped<ITokenRequestAdvisor<SchemataApplication>, HandleTokenRequest>();
        }
        var provider = services.BuildServiceProvider();
        return (new(client.Object, provider), application, client, validator, provider);
    }

    private sealed class HandleTokenRequest : ITokenRequestAdvisor<SchemataApplication>
    {
        public int Order => int.MaxValue;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, TokenRequestContext<SchemataApplication> request,
                                             CancellationToken ct = default) {
            request.Result = AuthorizationResult.SignIn(Principal(), new());
            return Task.FromResult(AdviseResult.Handle);
        }
    }
}
