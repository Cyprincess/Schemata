using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Features;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Caching.Skeleton;
using Schemata.Core;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;

namespace Schemata.Authorization.Tests;

public class ValidatorLifetimeShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostAccessTokenValidatorRemainsTheScopedAuthority(bool stateless) {
        var services = new ServiceCollection();
        var host = new Mock<IAccessTokenValidator<SchemataApplication, SchemataSecurity, SchemataToken>>(MockBehavior.Strict);
        var identity = new ClaimsIdentity([new("sub", "users/host")], "Bearer");
        host.Setup(validator => validator.ValidateAsync("host-token", "Bearer", CancellationToken.None))
            .ReturnsAsync(new ValidatedAccessToken(new(identity), "https://resource.example", "applications/host", null));
        services.AddScoped(_ => host.Object);
        if (stateless) {
            new StatelessJwtValidationFeature<SchemataApplication, SchemataSecurity, SchemataToken>()
                .ConfigureServices(services, new(), new());
        }
        services.AddAuthorizationExecution<SchemataApplication, SchemataAuthorization, SchemataScope,
            SchemataSubjectMapping, SchemataSecurity, SchemataToken>();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IAccessTokenValidator<SchemataApplication, SchemataSecurity, SchemataToken>>());
        using var scope = provider.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<IAccessTokenValidator<SchemataApplication, SchemataSecurity, SchemataToken>>();

        var validated = await validator.ValidateAsync("host-token", "Bearer");
        Assert.Equal("users/host", validated?.Principal.FindFirst("sub")?.Value);
    }

    [Fact]
    public void Resolve_The_Proof_And_Assertion_Validators_Through_Their_Real_Consumers_In_A_Validated_Scope() {
        using var provider = Provider();
        using var scope    = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<DPopProofValidator<SchemataToken>>();
        scope.ServiceProvider.GetRequiredService<ClientAssertionValidator<SchemataToken>>();

        Assert.Contains(
            scope.ServiceProvider.GetRequiredService<IEnumerable<ITokenRequestAdvisor<SchemataApplication>>>(),
            advisor => advisor is AdviceRequestDpop<SchemataApplication, SchemataToken>);
        Assert.Contains(
            scope.ServiceProvider.GetRequiredService<IEnumerable<IClientAuthentication<SchemataApplication>>>(),
            authentication => authentication is ClientSecretJwtAuthentication<SchemataApplication, SchemataSecurity, SchemataToken>);
        Assert.Contains(
            scope.ServiceProvider.GetRequiredService<IEnumerable<IClientAuthentication<SchemataApplication>>>(),
            authentication => authentication is PrivateKeyJwtAuthentication<SchemataApplication, SchemataSecurity, SchemataToken>);
    }

    [Fact]
    public void Give_Each_Scope_Its_Own_Validator_And_Reject_Root_Resolution() {
        using var provider = Provider();
        using var first    = provider.CreateScope();
        using var second   = provider.CreateScope();

        Assert.NotSame(
            first.ServiceProvider.GetRequiredService<DPopProofValidator<SchemataToken>>(),
            second.ServiceProvider.GetRequiredService<DPopProofValidator<SchemataToken>>());
        Assert.NotSame(
            first.ServiceProvider.GetRequiredService<ClientAssertionValidator<SchemataToken>>(),
            second.ServiceProvider.GetRequiredService<ClientAssertionValidator<SchemataToken>>());

        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<DPopProofValidator<SchemataToken>>());
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<ClientAssertionValidator<SchemataToken>>());
    }

    private static ServiceProvider Provider() {
        var services = new ServiceCollection();
        services.AddOptions();
        services.AddSingleton(Mock.Of<ICacheProvider>());
        services.AddSingleton(Mock.Of<IApplicationManager<SchemataApplication>>());
        services.AddSingleton(Mock.Of<ISecurityStore<SchemataSecurity>>());
        services.AddSingleton(Mock.Of<IHttpClientFactory>());
        services.AddKeyedScoped(SecurityConstants.TokenTypes.Nonce, (_, _) => Mock.Of<ITokenStore<SchemataToken>>());
        services.AddKeyedScoped(SecurityConstants.TokenTypes.Jti, (_, _) => Mock.Of<ITokenStore<SchemataToken>>());

        var configurators = new Configurators();
        new DemonstratingProofOfPossessionFeature<SchemataApplication, SchemataSecurity, SchemataToken>().ConfigureServices(services, new(), configurators);
        new ClientAssertionAuthenticationFeature<SchemataApplication, SchemataSecurity, SchemataToken>().ConfigureServices(services, new(), configurators);
        new JwtBearerGrantFeature<SchemataApplication, SchemataToken>().ConfigureServices(services, new(), configurators);

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }
}
