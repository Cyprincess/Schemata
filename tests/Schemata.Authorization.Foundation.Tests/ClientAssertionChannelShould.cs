using Schemata.Authorization.Foundation.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

public class ClientAssertionChannelShould
{
    private const string Issuer   = "https://issuer.example";
    private const string ParUri   = Issuer + Endpoints.Par;
    private const string TokenUri = Issuer + Endpoints.Token;

    [Fact]
    public void Return_An_Empty_List_When_Issuer_Is_Not_Configured() {
        var audiences = new ClientAssertionChannel().Audiences(new());

        Assert.Empty(audiences);
    }

    [Theory]
    [InlineData(Issuer, TokenUri)]
    [InlineData(Issuer + "/", TokenUri)]
    [InlineData(Issuer + "/tenant", Issuer + "/tenant" + Endpoints.Token)]
    [InlineData("https://Auth.Example:443/", "https://Auth.Example:443/Connect/Token")]
    public void Accept_The_Exact_Issuer_And_Token_Endpoint_As_Audiences(string issuer, string tokenUri) {
        var audiences = new ClientAssertionChannel().Audiences(new() { Issuer = issuer });

        Assert.Equal(new[] { issuer, tokenUri }, audiences);
    }

    [Fact]
    public void Append_The_Explicit_Endpoint_Audience_To_The_Base_List() {
        var audiences = new ClientAssertionChannel().Audiences(new() { Issuer = Issuer }, ParUri);

        Assert.Equal(new[] { Issuer, TokenUri, ParUri }, audiences);
    }

    [Fact]
    public void Deduplicate_When_The_Explicit_Audience_Equals_The_Token_Endpoint() {
        var audiences = new ClientAssertionChannel().Audiences(new() { Issuer = Issuer }, TokenUri);

        Assert.Equal(new[] { Issuer, TokenUri }, audiences);
    }
}