using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

public class RevocationRequestValidationShould
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Reject_Blank_Token_Before_Authentication_Or_Lookup(string token) {
        var auth = new Mock<IClientAuthenticationService<SchemataApplication>>(MockBehavior.Strict);
        var tokens = new Mock<ITokenStore<SchemataToken>>(MockBehavior.Strict);
        var services = new Mock<IServiceProvider>(MockBehavior.Strict);
        var handler = new RevocationHandler<SchemataApplication, SchemataToken>(
            auth.Object, tokens.Object, Options.Create(new SchemataAuthorizationOptions()));

        var error = await Assert.ThrowsAsync<OAuthException>(() =>
            handler.HandleAsync(new() { Token = token }, null, new AdviceContext(services.Object), default));

        Assert.Equal(OAuthErrors.InvalidRequest, error.Status);
        auth.VerifyNoOtherCalls();
        tokens.VerifyNoOtherCalls();
    }
}
