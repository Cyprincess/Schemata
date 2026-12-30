using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Features;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Tests;
using Schemata.Security.Skeleton.Entities;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public sealed class TokenExchangeDiscoveryShould
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task Advertise_Installed_Exchange_Even_Without_A_Profile(bool enabled, bool hasProfile, bool expected) {
        const string issuer = "https://issuer.example";
        var options = new SchemataAuthorizationOptions { Issuer = issuer };
        var services = new ServiceCollection();
        if (enabled) new TokenExchangeFeature<SchemataApplication>().ConfigureServices(services, new(), new());
        if (hasProfile) {
            services.AddKeyedScoped<ITokenExchangeHandler<SchemataApplication>>(
                $"{TokenTypeUris.IdToken}|{TokenTypeUris.AccessToken}", (_, _) => Mock.Of<ITokenExchangeHandler<SchemataApplication>>());
        }
        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var scopes = new Mock<IScopeManager<SchemataScope>>();
        scopes.Setup(value => value.ListAsync(null, CancellationToken.None)).Returns(AsyncEnumerable.Empty<SchemataScope>());
        var handler = new DiscoveryHandler<SchemataScope, SchemataSecurity>(
            Options.Create(options), TestSecurityKeys.CreateTokenService(options, seed: false), scopes.Object);

        var result = await handler.GetDiscoveryDocumentAsync(issuer, false, new(scope.ServiceProvider), CancellationToken.None);

        var document = Assert.IsType<DiscoveryDocument>(result.Data);
        Assert.Equal(issuer, document.Issuer);
        Assert.Equal(expected, Assert.IsAssignableFrom<System.Collections.Generic.IEnumerable<string>>(document.GrantTypesSupported)
            .Contains(GrantTypes.TokenExchange));
    }
}
