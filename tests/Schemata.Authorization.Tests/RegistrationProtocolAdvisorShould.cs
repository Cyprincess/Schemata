using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Security.Skeleton.Entities;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Tests;

public class RegistrationProtocolAdvisorShould
{
    [Fact]
    public async Task Project_Pushed_Authorization_Request_Metadata_Only_Through_Its_Advisor() {
        var advisor = new AdviceRegistrationPushedAuthorizationRequests<SchemataApplication>();
        var application = new SchemataApplication();
        var response = new RegistrationResponse();
        var ctx = new AdviceContext(new ServiceCollection().BuildServiceProvider());

        await advisor.AdviseAsync(ctx, new() { RequirePushedAuthorizationRequests = true }, application);
        await advisor.AdviseAsync(ctx, application, response);

        Assert.True(application.RequirePushedAuthorizationRequests);
        Assert.True(response.RequirePushedAuthorizationRequests);
    }

    [Fact]
    public async Task Shared_Mapper_Preserves_Validated_Jar_Metadata() {
        var options = new JwtSecuredAuthorizationRequestsOptions();
        options.SigningAlgorithms.Add(SigningAlgorithms.RsaSha256);
        var advisor = new AdviceRegistrationJwtSecuredAuthorizationRequests<SchemataApplication, SchemataSecurity>(
            Options.Create(options), RequestObjectMetadataShould.CreateDecrypter(options));
        var application = new SchemataApplication();
        var response = new RegistrationResponse();
        var ctx = new AdviceContext(new ServiceCollection().BuildServiceProvider());

        var request = new RegisterRequest {
            GrantTypes = [GrantTypes.ClientCredentials],
            TokenEndpointAuthMethod = ClientAuthMethods.ClientSecretBasic,
            RequestObjectSigningAlg = SigningAlgorithms.RsaSha256,
            RequireSignedRequestObject = true,
        };
        await advisor.AdviseAsync(ctx, request, application);
        await Schemata.Authorization.Foundation.Services.RegistrationMetadataMapper.ApplyAsync(application, request,
            Options.Create(new SchemataAuthorizationOptions()),
            new Moq.Mock<System.Net.Http.IHttpClientFactory>().Object);
        response = await Schemata.Authorization.Foundation.Services.RegistrationMetadataMapper.ToResponse(application,
            new Moq.Mock<Schemata.Authorization.Skeleton.Services.IApplicationSecurityMetadataStore>().Object);

        Assert.Equal(SigningAlgorithms.RsaSha256, application.RequestObjectSigningAlg);
        Assert.True(application.RequireSignedRequestObject);
        Assert.Equal(SigningAlgorithms.RsaSha256, response.RequestObjectSigningAlg);
        Assert.True(response.RequireSignedRequestObject);
    }

    [Fact]
    public async Task Reject_Unsupported_Jwt_Request_Metadata_Through_The_Protocol_Advisor() {
        var options = new JwtSecuredAuthorizationRequestsOptions();
        var advisor = new AdviceRegistrationJwtSecuredAuthorizationRequests<SchemataApplication, SchemataSecurity>(
            Options.Create(options), RequestObjectMetadataShould.CreateDecrypter(options));
        var ctx = new AdviceContext(new ServiceCollection().BuildServiceProvider());

        var exception = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(
            ctx,
            new() { RequestObjectSigningAlg = SigningAlgorithms.RsaSha256 },
            new SchemataApplication()));

        Assert.Equal(OAuthErrors.InvalidClientMetadata, exception.Status);
    }
}
