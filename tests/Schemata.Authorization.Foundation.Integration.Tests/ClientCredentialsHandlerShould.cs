using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

using Schemata.Authorization.Tests;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public class ClientCredentialsHandlerShould
{
    private static SchemataApplication CreateApplication(
        string? type    = null,
        bool   hasGrant = true,
        string clientId = "test-client",
        Guid   uid      = default
    ) {
        var app = new SchemataApplication {
            Uid         = uid == Guid.Empty ? Guid.NewGuid() : uid,
            ClientId    = clientId,
            ApplicationType = type,
            Permissions = new List<string>(),
        };

        if (hasGrant) {
            app.GrantTypes = [GrantTypes.ClientCredentials];
        }

        return app;
    }

    private static (ClientCredentialsHandler<SchemataApplication> handler,
        Mock<IApplicationManager<SchemataApplication>> manager,
        ServiceProvider sp) CreateHandler(SchemataApplication application, bool authenticated = true) {
        var clientAuth = new Mock<IClientAuthenticationService<SchemataApplication>>(MockBehavior.Strict);
        var manager = new Mock<IApplicationManager<SchemataApplication>>(MockBehavior.Strict);
        manager.SetupTypedMetadata();

        clientAuth.Setup(c => c.AuthenticateAsync(It.IsAny<Dictionary<string, List<string?>>?>(),
                                                  It.IsAny<Dictionary<string, List<string?>>?>(),
                                                  It.IsAny<Dictionary<string, List<string?>>?>(),
                                                  It.IsAny<CancellationToken>(),
                                                  It.IsAny<string?>()))
                  .ReturnsAsync(new ClientAuthenticationResult<SchemataApplication> {
                      Application = application,
                      Method = authenticated ? ClientAuthMethods.ClientSecretPost : ClientAuthMethods.None,
                      Authenticated = authenticated,
                  });

        foreach (var perm in application.Permissions!) {
            manager.Setup(m => m.HasPermissionAsync(application, perm, It.IsAny<CancellationToken>()))
                   .ReturnsAsync(true);
        }

        var services = new ServiceCollection();
        services.AddSingleton(manager.Object);
        services.TryAddEnumerable(ServiceDescriptor
                                     .Scoped<ITokenRequestAdvisor<SchemataApplication>,
                                          AdviceRequestGrantPermission<SchemataApplication>>());
        var sp = services.BuildServiceProvider();

        var handler = new ClientCredentialsHandler<SchemataApplication>(clientAuth.Object);
        return (handler, manager, sp);
    }

    private static TokenRequest CreateRequest(string clientId = "test-client", string secret = "correct-secret") {
        return new() {
            ClientId = clientId, ClientSecret = secret, GrantType = GrantTypes.ClientCredentials,
        };
    }

    [Fact]
    public async Task Accept_ValidConfidentialClient() {
        var application = CreateApplication();
        var (handler, _, sp) = CreateHandler(application);
        using var provider = sp;
        var advice = new AdviceContext(provider);
        var       request = CreateRequest();

        var result = await handler.HandleAsync(request, null, null,advice,  CancellationToken.None);

        Assert.Equal(AuthorizationStatus.SignIn, result.Status);
        Assert.Equal("test-client", Assert.Single(result.Principal!.Claims, claim => claim.Type == Claims.ClientId).Value);
        var identity = Assert.Single(result.Principal!.Identities);
        Assert.True(identity.IsAuthenticated);
        Assert.Equal(SchemataAuthorizationSchemes.Bearer, identity.AuthenticationType);
        Assert.NotNull(result.Properties);
        Assert.Equal(GrantTypes.ClientCredentials, result.Properties![Properties.GrantType]);
    }

    [Fact]
    public async Task Reject_PublicClient_Without_Verified_Credential() {
        // RFC 6749 §4.4.2: client credentials demand a confidential client whose credential was
        // verified; a public client identified through none is not an authenticated authority.
        var application = CreateApplication(ApplicationTypes.Native);
        var (handler, _, sp) = CreateHandler(application, authenticated: false);
        using var provider = sp;
        var advice = new AdviceContext(provider);
        var       request = CreateRequest(secret: string.Empty);

        var ex = await Assert.ThrowsAsync<OAuthException>(() => handler.HandleAsync(
                                                              request, null, null,advice,  CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidClient, ex.Status);
    }

    [Fact]
    public async Task Reject_ClientWithoutGrantPermission() {
        var application = CreateApplication(hasGrant: false);
        var (handler, manager, sp) = CreateHandler(application);
        using var provider = sp;
        var advice = new AdviceContext(provider);
        manager.Setup(m => m.HasPermissionAsync(application, "g:client_credentials", It.IsAny<CancellationToken>()))
               .ReturnsAsync(false);

        var request = CreateRequest();

        var ex = await Assert.ThrowsAsync<OAuthException>(() => handler.HandleAsync(
                                                              request, null, null,advice,  CancellationToken.None));
        Assert.Equal(OAuthErrors.UnauthorizedClient, ex.Status);
    }
}
