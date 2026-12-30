using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Identity.Foundation;
using Xunit;

namespace Schemata.Authorization.Identity.Tests;

public sealed class IdentityHostSessionStoreShould
{
    [Fact]
    public async Task Clear_Identity_Ticket_Only_When_It_Owns_The_Selected_Target() {
        var http           = new DefaultHttpContext();
        var authentication = new Mock<Microsoft.AspNetCore.Authentication.IAuthenticationService>(MockBehavior.Strict);
        var ticket = new ClaimsPrincipal(new ClaimsIdentity([
            new(SchemataConstants.IdentityClaims.Subject, "user-1"),
            new("sid", "sid-1"),
        ], IdentityConstants.ApplicationScheme));
        authentication.Setup(value => value.AuthenticateAsync(http, IdentityConstants.ApplicationScheme))
                      .ReturnsAsync(Microsoft.AspNetCore.Authentication.AuthenticateResult.Success(
                                        new(
                                            ticket, IdentityConstants.ApplicationScheme)));
        authentication.Setup(value => value.SignOutAsync(
                                 http, IdentityConstants.ApplicationScheme,
                                 It.IsAny<Microsoft.AspNetCore.Authentication.AuthenticationProperties?>()))
                      .Returns(Task.CompletedTask);
        using var services = new ServiceCollection()
                              .AddSingleton(authentication.Object)
                              .AddSingleton(Options.Create(new SchemataIdentityOptions()))
                              .BuildServiceProvider();
        http.RequestServices = services;
        var store = new IdentityHostSessionStore(
            new HttpContextAccessor { HttpContext = http },
            Options.Create(new SchemataAuthorizationOptions { SessionIdClaimType = "sid" }));

        await store.ClearAsync("sid-1", new(new ClaimsIdentity("other")), "user-1");

        authentication.Verify(value => value.SignOutAsync(
                                  http, IdentityConstants.ApplicationScheme,
                                  It.IsAny<Microsoft.AspNetCore.Authentication.AuthenticationProperties?>()), Times.Once);
    }

    [Fact]
    public async Task Preserve_Identity_Ticket_When_It_Does_Not_Own_The_Selected_Target() {
        var http           = new DefaultHttpContext();
        var authentication = new Mock<Microsoft.AspNetCore.Authentication.IAuthenticationService>(MockBehavior.Strict);
        var ticket = new ClaimsPrincipal(new ClaimsIdentity([
            new(SchemataConstants.IdentityClaims.Subject, "user-1"),
            new("sid", "sid-current"),
        ], IdentityConstants.ApplicationScheme));
        authentication.Setup(value => value.AuthenticateAsync(http, IdentityConstants.ApplicationScheme))
                      .ReturnsAsync(Microsoft.AspNetCore.Authentication.AuthenticateResult.Success(
                                        new(
                                            ticket, IdentityConstants.ApplicationScheme)));
        using var services = new ServiceCollection()
                              .AddSingleton(authentication.Object)
                              .AddSingleton(Options.Create(new SchemataIdentityOptions()))
                              .BuildServiceProvider();
        http.RequestServices = services;
        var store = new IdentityHostSessionStore(
            new HttpContextAccessor { HttpContext = http },
            Options.Create(new SchemataAuthorizationOptions { SessionIdClaimType = "sid" }));

        await store.ClearAsync("sid-other", ticket, "user-1");

        authentication.Verify(value => value.SignOutAsync(
                                  It.IsAny<HttpContext>(), It.IsAny<string>(),
                                  It.IsAny<Microsoft.AspNetCore.Authentication.AuthenticationProperties?>()), Times.Never);
    }
}
