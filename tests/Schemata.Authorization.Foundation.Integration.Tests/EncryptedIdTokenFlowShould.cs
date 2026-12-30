using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Component")]
public class EncryptedIdTokenFlowShould
{
    private const string ClientId = "encrypted-client";
    private const string RedirectUri = "https://rp.example/cb";
    private const string PkceChallenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";
    private const string PkceVerifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";

    [Fact]
    public async Task Encrypt_Token_Response_And_Callback_After_All_Inner_Claims_Are_Complete() {
        using var factory = new WebAppFactory().WithHistoricalFlows().WithAuthenticatedInteraction();
        using var clientKey = RSA.Create(2048);
        await SeedAsync(factory, clientKey);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        using var scope = factory.Services.CreateScope();

        using var authorize = await client.GetAsync(Endpoints.Authorize
            + $"?client_id={ClientId}&redirect_uri={Uri.EscapeDataString(RedirectUri)}"
            + "&response_type=code%20id_token%20token&scope=openid&nonce=nonce-1&state=state-1"
            + $"&code_challenge={PkceChallenge}&code_challenge_method=S256");
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var interaction = Assert.IsType<Uri>(authorize.Headers.Location);
        Assert.Equal("https://localhost/interact", interaction.GetLeftPart(UriPartial.Path));
        var fields = HttpUtility.ParseQueryString(interaction.Query);
        using var approval = new HttpRequestMessage(HttpMethod.Post, "/connect/interact") {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> {
                [Parameters.Code] = Assert.IsType<string>(fields[Parameters.Code]),
                [Parameters.CodeType] = Assert.IsType<string>(fields[Parameters.CodeType]),
            }),
        };
        approval.Headers.Authorization = new(WebAppFactory.InteractionScheme);

        using var callback = await client.SendAsync(approval);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        var location = Assert.IsType<Uri>(callback.Headers.Location);
        Assert.Equal(RedirectUri, location.GetLeftPart(UriPartial.Path));
        var callbackParameters = HttpUtility.ParseQueryString(location.Fragment.TrimStart('#'));
        var code = Assert.IsType<string>(callbackParameters[Parameters.Code]);
        var callbackClaims = await DecryptAndValidateAsync(scope.ServiceProvider, clientKey,
            Assert.IsType<string>(callbackParameters[Parameters.IdToken]));
        Assert.Equal("nonce-1", callbackClaims.FindFirst(Claims.Nonce)?.Value);
        AssertHash(Assert.IsType<string>(callbackParameters[Parameters.AccessToken]), callbackClaims.FindFirst(Claims.AtHash)?.Value);
        AssertHash(code, callbackClaims.FindFirst(Claims.CHash)?.Value);

        using var grant = new FormUrlEncodedContent(new Dictionary<string, string> {
            [Parameters.ClientId] = ClientId,
            [Parameters.Code] = code,
            [Parameters.GrantType] = GrantTypes.AuthorizationCode,
            [Parameters.RedirectUri] = RedirectUri,
            ["code_verifier"] = PkceVerifier,
        });
        using var token = await client.PostAsync(Endpoints.Token, grant);
        Assert.Equal(HttpStatusCode.OK, token.StatusCode);
        using var tokenBody = await JsonDocument.ParseAsync(await token.Content.ReadAsStreamAsync());
        var tokenClaims = await DecryptAndValidateAsync(scope.ServiceProvider, clientKey,
            Assert.IsType<string>(tokenBody.RootElement.GetProperty("id_token").GetString()));
        Assert.Equal("nonce-1", tokenClaims.FindFirst(Claims.Nonce)?.Value);
        AssertHash(Assert.IsType<string>(tokenBody.RootElement.GetProperty("access_token").GetString()),
            tokenClaims.FindFirst(Claims.AtHash)?.Value);

        using var discovery = await JsonDocument.ParseAsync(
            await client.GetStreamAsync("/.well-known/openid-configuration"));
        Assert.Equal([EncryptionAlgorithms.RsaOaep],
            discovery.RootElement.GetProperty("id_token_encryption_alg_values_supported").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal([
                ContentEncryptionAlgorithms.Aes128CbcHmacSha256,
                ContentEncryptionAlgorithms.Aes192CbcHmacSha384,
                ContentEncryptionAlgorithms.Aes256CbcHmacSha512,
            ],
            discovery.RootElement.GetProperty("id_token_encryption_enc_values_supported").EnumerateArray().Select(value => value.GetString()));
    }

    private static async Task<ClaimsPrincipal> DecryptAndValidateAsync(
        IServiceProvider services,
        RSA clientKey,
        string encrypted
    ) {
        var outer = new JsonWebToken(encrypted);
        Assert.Equal("JWT", outer.Cty);
        var inner = new JsonWebTokenHandler().DecryptToken(outer, new TokenValidationParameters {
            TokenDecryptionKey = new RsaSecurityKey(clientKey),
        });
        Assert.Equal(SigningAlgorithms.RsaSha256, new JsonWebToken(inner).Alg);
        return await services.GetRequiredService<TokenService<SchemataSecurity>>().Validate(inner)
            ?? throw new InvalidOperationException("The inner ID token did not validate.");
    }

    private static void AssertHash(string value, string? hash) {
        Assert.False(string.IsNullOrWhiteSpace(hash));
        var digest = SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(value));
        Assert.Equal(Base64UrlEncoder.Encode(digest.AsSpan(0, digest.Length / 2).ToArray()), hash);
    }

    private static async Task SeedAsync(WebAppFactory factory, RSA clientKey) {
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var application = new SchemataApplication {
            Name = ClientId, ClientId = ClientId, TokenEndpointAuthMethod = ClientAuthMethods.None,
            GrantTypes = [GrantTypes.AuthorizationCode, GrantTypes.Implicit],
            Permissions = ["e:/Connect/Authorize", "e:/Connect/Token"],
            ResponseTypes = [ResponseTypes.Code, "code id_token token"], Scope = Scopes.OpenId,
            RedirectUris = [RedirectUri], IdTokenEncryptedResponseAlg = EncryptionAlgorithms.RsaOaep,
        };
        await services.GetRequiredService<IApplicationManager<SchemataApplication>>().CreateAsync(application);
        var key = clientKey.ExportParameters(false);
        await services.GetRequiredService<ISecurityStore<SchemataSecurity>>().CreateAsync(new() {
            Parent = SecurityParents.Application(application), Key = "encrypted-id-client",
            Kind = SecurityConstants.Kinds.Jwks, Usage = SecurityConstants.Usages.Authentication,
            Status = SecurityConstants.Statuses.Valid,
            Value = JsonSerializer.Serialize(new {
                keys = new[] {
                    new { kty = "RSA", kid = "encrypted-id-client", use = "enc", alg = EncryptionAlgorithms.RsaOaep,
                        n = Base64UrlEncoder.Encode(key.Modulus!), e = Base64UrlEncoder.Encode(key.Exponent!) },
                },
            }),
        });
    }
}
