using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Abstractions.Advisors;
using System.Threading.Tasks;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

public class ImplicitAndHybridFlowShould
{
    [Theory]
    [InlineData(null, "id_token", false)]
    [InlineData("https://issuer.example/Connect/Authorize", "code", false)]
    [InlineData("https://issuer.example/Connect/Authorize", "id_token", true)]
    [InlineData("https://issuer.example/Connect/Authorize", "code token", true)]
    public async Task Advertise_Implicit_Only_With_A_Usable_Implicit_Response(string? endpoint, string responseType, bool supported) {
        using var services = new ServiceCollection().BuildServiceProvider();
        var document = new DiscoveryDocument {
            AuthorizationEndpoint = endpoint,
            ResponseTypesSupported = [responseType],
            GrantTypesSupported = [],
        };
        var discovery = new DiscoveryContext { Document = document };

        await new AdviceDiscoveryImplicitGrant().AdviseAsync(new AdviceContext(services), discovery);

        Assert.Equal(supported, document.GrantTypesSupported.Contains(GrantTypes.Implicit));
    }

    [Fact]
    public async Task Not_Advertise_The_Implicit_Grant_For_The_Default_Code_Flow() {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var ctx = new AdviceContext(provider);
        var document = new DiscoveryDocument();
        var discovery = new DiscoveryContext { Document = document, Issuer = "https://issuer.example" };
        var advisor = new AdviceDiscoveryCodeFlow(Options.Create(new CodeFlowOptions()));

        await advisor.AdviseAsync(ctx, discovery);

        Assert.NotNull(document.GrantTypesSupported);
        Assert.Contains(GrantTypes.AuthorizationCode, document.GrantTypesSupported!);
        Assert.DoesNotContain(GrantTypes.Implicit, document.GrantTypesSupported!);
    }
}
