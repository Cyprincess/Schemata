using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Skeleton.Models;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

public class AdviceClaimsAudienceShould
{
    private static AuthorizationClaimContext Issuance() => new();

    private static AdviceContext Ctx() => new(new ServiceCollection().BuildServiceProvider());

    private static AdviceClaimsAudience Create(string? defaultResource = null) {
        return new(Options.Create(new SchemataAuthorizationOptions {
            Issuer = "https://as.example", DefaultResource = defaultResource,
        }));
    }

    [Fact]
    public async Task Mint_Both_Audiences_Tagged_By_Destination() {
        var advisor = Create("https://api.example");
        var claims = new List<Claim> {
            new(IdentityClaims.Subject, "user-1"),
            new(Claims.ClientId,        "client-1"),
        };

        await advisor.AdviseAsync(Ctx(), claims, Issuance(), CancellationToken.None);

        var at = claims.Single(c => c.Type == Claims.Audience && c.Properties.ContainsKey(ClaimDestinations.AccessToken));
        Assert.Equal("https://api.example", at.Value);
        var id = claims.Single(c => c.Type == Claims.Audience && c.Properties.ContainsKey(ClaimDestinations.IdentityToken));
        Assert.Equal("client-1", id.Value);
    }

    [Fact]
    public async Task Fall_Back_To_The_Issuer_When_No_Default_Resource_Is_Configured() {
        var advisor = Create();
        var claims = new List<Claim> { new(Claims.ClientId, "client-1") };

        await advisor.AdviseAsync(Ctx(), claims, Issuance(), CancellationToken.None);

        Assert.Contains(claims, c => c.Type == Claims.Audience && c.Value == "https://as.example");
    }

    [Fact]
    public async Task Skip_The_Id_Token_Audience_Without_A_Client_Id() {
        var advisor = Create();
        var claims = new List<Claim> { new(IdentityClaims.Subject, "user-1") };

        await advisor.AdviseAsync(Ctx(), claims, Issuance(), CancellationToken.None);

        var audience = Assert.Single(claims, c => c.Type == Claims.Audience);
        Assert.Equal("https://as.example", audience.Value);
        Assert.True(audience.Properties.ContainsKey(ClaimDestinations.AccessToken));
        Assert.False(audience.Properties.ContainsKey(ClaimDestinations.IdentityToken));
    }

    [Fact]
    public async Task Preserve_An_Explicit_Access_Audience_And_Mint_The_Client_Audience() {
        var advisor = Create();
        var claims  = new List<Claim> {
            new(Claims.Audience, "https://explicit.example"),
            new(Claims.ClientId, "client-1"),
        };

        await advisor.AdviseAsync(Ctx(), claims, Issuance(), CancellationToken.None);

        // The explicit audience stays untouched and untagged, so the destination split
        // routes it to both tokens.
        var access = Assert.Single(claims, c => c.Type == Claims.Audience && c.Value == "https://explicit.example");
        Assert.Empty(access.Properties);
        // OIDC Core §2: the ID-token aud is the client_id even beside explicit access
        // audiences, as its own destination-tagged claim.
        var identity = Assert.Single(claims, c => c.Type == Claims.Audience && c.Properties.ContainsKey(ClaimDestinations.IdentityToken));
        Assert.Equal("client-1", identity.Value);
        Assert.Equal(2, claims.Count(c => c.Type == Claims.Audience));
    }
}