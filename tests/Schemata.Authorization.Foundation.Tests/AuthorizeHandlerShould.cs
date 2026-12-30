using System;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Schemata.Authorization.Skeleton.Models;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

using Schemata.Authorization.Tests;

namespace Schemata.Authorization.Foundation.Tests;

public class AuthorizeHandlerShould
{
    private static (AuthorizeHandler<SchemataApplication, SchemataSecurity, SchemataToken> Handler, IServiceProvider Sp)
        CreateHandler() {
        var opts = new SchemataAuthorizationOptions { Issuer = "https://localhost", InteractionUri = "https://localhost/consent" };

        var tokens = new Mock<ITokenStore<SchemataToken>>();
        tokens.Setup(t => t.CreateAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(),
                                               It.IsAny<Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>?>()))
              .ReturnsAsync((SchemataToken t, CancellationToken _, Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>? _) => t);

        var tokenService = TestSecurityKeys.CreateTokenService(opts);
        var jsonOpts     = Options.Create(new JsonSerializerOptions());

        var services = new ServiceCollection();
        var sp       = services.BuildServiceProvider();

        return (new(new Mock<Schemata.Authorization.Skeleton.Managers.IApplicationManager<SchemataApplication>>().Object,
            tokens.Object, tokenService, Options.Create(opts), jsonOpts), sp);
    }

    private static ClaimsPrincipal AuthenticatedUser(string subject = "user-1") {
        return new(new ClaimsIdentity([new(IdentityClaims.Subject, subject)], "test"));
    }

    [Fact]
    public async Task ThrowInvalidClient_WhenApplicationMissing() {
        // An empty advisor pipeline leaves the application unresolved.
        var (handler, sp) = CreateHandler();
        var advice = new AdviceContext(sp);
        var       request = new AuthorizeRequest { ClientId = "test", ResponseType = "code" };

        var ex = await Assert.ThrowsAsync<OAuthException>(() => handler.AuthorizeAsync(
                                                              request, AuthenticatedUser(), advice, CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidClient, ex.Status);
    }
}
