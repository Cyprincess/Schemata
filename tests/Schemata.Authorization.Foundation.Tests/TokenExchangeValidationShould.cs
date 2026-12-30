using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Errors;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

public sealed class TokenExchangeValidationShould
{
    [Theory]
    [InlineData("", TokenTypeUris.AccessToken, null, null, Parameters.SubjectToken)]
    [InlineData("some-token", "", null, null, Parameters.SubjectTokenType)]
    [InlineData("ref-1", TokenTypeUris.AccessToken, "actor-1", null, Parameters.ActorTokenType)]
    [InlineData("ref-1", TokenTypeUris.AccessToken, null, TokenTypeUris.AccessToken, Parameters.ActorToken)]
    public async Task Reject_Incomplete_Token_Pairs_Before_Authenticating_The_Client(
        string subject, string subjectType, string? actor, string? actorType, string parameter
    ) {
        var client = new Mock<IClientAuthenticationService<SchemataApplication>>(MockBehavior.Strict);
        var services = new Mock<IServiceProvider>(MockBehavior.Strict);
        var handler = new TokenExchangeHandler<SchemataApplication>(client.Object, services.Object);
        var request = new TokenRequest {
            GrantType = GrantTypes.TokenExchange, SubjectToken = subject, SubjectTokenType = subjectType,
            ActorToken = actor, ActorTokenType = actorType,
        };

        var error = await Assert.ThrowsAsync<OAuthException>(() =>
            handler.HandleAsync(request, null, null, new(services.Object), CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidRequest, error.Status);
        Assert.Equal(parameter, Assert.IsType<ErrorInfoDetail>(Assert.Single(error.Details!)).Metadata?["value"]);
        client.VerifyNoOtherCalls();
        services.VerifyNoOtherCalls();
    }
}
