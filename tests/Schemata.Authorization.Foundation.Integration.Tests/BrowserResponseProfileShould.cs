using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Features;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Tests;
using Schemata.Security.Skeleton.Entities;
using Xunit;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public class BrowserResponseProfileShould
{
    [Theory]
    [InlineData("implicit", new[] { "id_token", "id_token token", "token" })]
    [InlineData("hybrid", new[] { "code id_token", "code id_token token", "code token" })]
    [InlineData("none", new[] { "none" })]
    public async Task A_Standalone_Profile_Advertises_Only_Its_Response_Types(string profile, string[] responses) {
        const string issuer = "https://issuer.example";
        var services = new ServiceCollection();
        services.Configure<SchemataAuthorizationOptions>(options => options.InteractionUri = issuer + "/interact");
        services.AddSingleton(Options.Create(new CodeFlowOptions()));
        services.AddScoped<IDiscoveryAdvisor, AdviceDiscoveryBase>();
        new AuthorizationCodeFlowFeature<SchemataApplication, SchemataAuthorization, SchemataScope, SchemataSecurity, SchemataToken>()
            .ConfigureServices(services, new(), new());
        IAuthorizationFlowFeature feature = profile switch {
            "implicit" => new ImplicitFlowFeature(),
            "hybrid" => new HybridFlowFeature(),
            "none" => new NoneFlowFeature(),
            _ => throw new ArgumentOutOfRangeException(nameof(profile)),
        };
        feature.ConfigureServices(services, new(), new());
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var options = scope.ServiceProvider.GetRequiredService<IOptions<SchemataAuthorizationOptions>>();
        var scopes = new Mock<IScopeManager<SchemataScope>>();
        scopes.Setup(manager => manager.ListAsync(It.IsAny<IEnumerable<string>>(), default))
              .Returns(EmptyScopes());
        var handler = new DiscoveryHandler<SchemataScope, SchemataSecurity>(options,
            TestSecurityKeys.CreateTokenService(new() { Issuer = issuer }), scopes.Object);

        var result = await handler.GetDiscoveryDocumentAsync(issuer, true, new AdviceContext(scope.ServiceProvider), default);

        var document = Assert.IsType<DiscoveryDocument>(result.Data);
        Assert.True(new HashSet<string>(responses, StringComparer.Ordinal) { "code" }.SetEquals(document.ResponseTypesSupported!));
        Assert.Equal(profile != "none", document.GrantTypesSupported!.Contains("implicit"));
        Assert.Equal(profile != "none", document.ResponseModesSupported!.Contains("fragment"));
    }

    private static async IAsyncEnumerable<SchemataScope> EmptyScopes() {
        await Task.CompletedTask;
        yield break;
    }
}
