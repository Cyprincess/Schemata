using System;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Integration.Tests.Fixtures;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Security.Foundation;
using Schemata.Security.Foundation.Services;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class KeyRotationFlowShould
{
    private const string Issuer = "https://localhost";

    [Fact]
    public async Task Rotation_Preserves_Previous_Tokens_And_Publishes_Only_The_Current_Encryption_Key() {
        await using var factory = new WebAppFactory();
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISecurityStore<SchemataSecurity>>();
        var tokens = scope.ServiceProvider.GetRequiredService<TokenService<SchemataSecurity>>();
        var rotation = scope.ServiceProvider.GetRequiredService<SecurityKeyRotationService<SchemataSecurity>>();
        var parent = SecurityParents.Issuer(Issuer);
        var previousSigning = await ActiveAsync(store, parent, SecurityConstants.Usages.Signing);
        var previousEncryption = await ActiveAsync(store, parent, SecurityConstants.Usages.Encryption);
        var now = DateTimeOffset.UtcNow;
        var previousJwt = await IssueAsync(tokens, now, encrypt: false);
        var previousJwe = await IssueAsync(tokens, now, encrypt: true);
        Assert.Equal(previousSigning.Kid, new JsonWebToken(previousJwt).Kid);
        Assert.Equal(previousEncryption.Kid, new JsonWebToken(previousJwe).Kid);

        var currentSigning = await rotation.RotateAsync(
            parent, SecurityConstants.Usages.Signing, SecurityConstants.Algorithms.Rsa, default);
        var currentEncryption = await rotation.RotateAsync(
            parent, SecurityConstants.Usages.Encryption, SecurityConstants.Algorithms.Rsa, default);
        var currentJwt = await IssueAsync(tokens, now, encrypt: false);
        var currentJwe = await IssueAsync(tokens, now, encrypt: true);

        Assert.NotEqual(previousSigning.Kid, currentSigning.Kid);
        Assert.NotEqual(previousEncryption.Kid, currentEncryption.Kid);
        Assert.Equal(currentSigning.Kid, new JsonWebToken(currentJwt).Kid);
        Assert.Equal(currentEncryption.Kid, new JsonWebToken(currentJwe).Kid);
        Assert.Equal("users/key-rotation", (await tokens.Validate(previousJwt))?.FindFirst("sub")?.Value);
        Assert.Equal("users/key-rotation", (await tokens.Validate(previousJwe))?.FindFirst("sub")?.Value);
        Assert.Equal("users/key-rotation", (await tokens.Validate(currentJwt))?.FindFirst("sub")?.Value);
        Assert.Equal("users/key-rotation", (await tokens.Validate(currentJwe))?.FindFirst("sub")?.Value);

        using var jwks = JsonDocument.Parse(await client.GetStringAsync("/.well-known/jwks"));
        Assert.Equal(new[] { previousSigning.Kid, currentSigning.Kid }.Order(StringComparer.Ordinal), Kids(jwks, "sig"));
        Assert.Equal(currentEncryption.Kid, Assert.Single(Kids(jwks, "enc")));
    }

    [Fact]
    public async Task Retired_Material_Verifies_And_Decrypts_Until_The_Configured_Boundary() {
        var clock = new FakeTimeProvider(new(2035, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var factory = new WebAppFactory(configure: services => {
            services.AddSingleton<TimeProvider>(clock);
            services.Configure<SchemataSecurityOptions>(o => o.RetiredKeyRetention = TimeSpan.FromHours(2));
        });
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var tokens = services.GetRequiredService<TokenService<SchemataSecurity>>();
        var rotation = services.GetRequiredService<SecurityKeyRotationService<SchemataSecurity>>();
        var store = services.GetRequiredService<ISecurityStore<SchemataSecurity>>();
        var authorization = services.GetRequiredService<IOptions<SchemataAuthorizationOptions>>();
        var contentAlgorithm = authorization.Value.ContentEncryptionAlgorithm;
        var jar = new JwtSecuredAuthorizationRequestsOptions();
        jar.EncryptionAlgorithms.Add(EncryptionAlgorithms.RsaOaep);
        jar.ContentEncryptionAlgorithms.Add(contentAlgorithm);
        var decrypter = new RequestObjectDecrypter<SchemataSecurity>(Options.Create(jar), authorization,
            services.GetRequiredService<IOptions<SchemataSecurityOptions>>(), store, clock);
        var application = new SchemataApplication {
            RequestObjectEncryptionAlg = EncryptionAlgorithms.RsaOaep,
            RequestObjectEncryptionEnc = contentAlgorithm,
        };
        var now = clock.GetUtcNow();
        var jwt = await IssueAsync(tokens, now, encrypt: false);
        var jwe = await IssueAsync(tokens, now, encrypt: true);
        var previousSigning = new JsonWebToken(jwt).Kid;

        var signing = await rotation.RotateAsync(Issuer, SecurityConstants.Usages.Signing, SecurityConstants.Algorithms.Rsa, default);
        var encryption = await rotation.RotateAsync(Issuer, SecurityConstants.Usages.Encryption, SecurityConstants.Algorithms.Rsa, default);

        clock.Advance(TimeSpan.FromHours(2) - TimeSpan.FromTicks(1));
        Assert.Equal("users/key-rotation", (await tokens.Validate(jwt))?.FindFirst("sub")?.Value);
        Assert.Equal("users/key-rotation", (await tokens.Validate(jwe))?.FindFirst("sub")?.Value);
        Assert.Equal("users/key-rotation", new JsonWebToken(await decrypter.DecryptAsync(jwe, application)).Subject);
        using var retained = JsonDocument.Parse(await client.GetStringAsync("/.well-known/jwks"));
        Assert.Equal(new[] { previousSigning, signing.Kid }.Order(StringComparer.Ordinal), Kids(retained, "sig"));
        Assert.Equal(encryption.Kid, Assert.Single(Kids(retained, "enc")));

        clock.Advance(TimeSpan.FromTicks(1));
        Assert.Null(await tokens.Validate(jwt));
        Assert.Null(await tokens.Validate(jwe));
        var error = await Assert.ThrowsAsync<OAuthException>(() => decrypter.DecryptAsync(jwe, application));
        Assert.Equal(OAuthErrors.InvalidRequestObject, error.Status);
        using var expired = JsonDocument.Parse(await client.GetStringAsync("/.well-known/jwks"));
        Assert.Equal(signing.Kid, Assert.Single(Kids(expired, "sig")));
        Assert.Equal(encryption.Kid, Assert.Single(Kids(expired, "enc")));
    }

    [Fact]
    public async Task Issuance_Discovery_And_Jwks_Switch_At_Activation_And_Retirement() {
        var clock = new FakeTimeProvider(new(2035, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var factory = new WebAppFactory("Navigation", services => services.AddSingleton<TimeProvider>(clock));
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISecurityStore<SchemataSecurity>>();
        var tokens = scope.ServiceProvider.GetRequiredService<TokenService<SchemataSecurity>>();
        var previousSigning = await ActiveAsync(store, Issuer, SecurityConstants.Usages.Signing);
        var previousEncryption = await ActiveAsync(store, Issuer, SecurityConstants.Usages.Encryption);
        clock.Advance(TimeSpan.FromSeconds(1));
        var now = clock.GetUtcNow();
        var activates = now.AddSeconds(10);
        var retires = activates.AddSeconds(30);

        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var rsa = RSA.Create(2048);
        await store.CreateAsync(new() {
            Name = "scheduled-signer", Kid = "scheduled-signer", Parent = Issuer,
            Usage = SecurityConstants.Usages.Signing, Status = SecurityConstants.Statuses.Valid,
            Kind = SecurityConstants.Kinds.PrivateKey, Algorithm = SecurityConstants.Algorithms.P256,
            Value = ec.ExportPkcs8PrivateKeyPem(), ActivationTime = activates.UtcDateTime, RetirementTime = retires.UtcDateTime,
        });
        await store.CreateAsync(new() {
            Name = "scheduled-recipient", Kid = "scheduled-recipient", Parent = Issuer,
            Usage = SecurityConstants.Usages.Encryption, Status = SecurityConstants.Statuses.Valid,
            Kind = SecurityConstants.Kinds.PrivateKey, Algorithm = SecurityConstants.Algorithms.Rsa,
            Value = rsa.ExportPkcs8PrivateKeyPem(), ActivationTime = activates.UtcDateTime, RetirementTime = retires.UtcDateTime,
        });

        await AssertCurrentAsync(previousSigning.Kid, previousEncryption.Kid,
            [previousSigning.Kid], [previousEncryption.Kid], ["RS256"], TimeSpan.FromMinutes(5));

        clock.Advance(activates - now);
        await AssertCurrentAsync("scheduled-signer", "scheduled-recipient",
            [previousSigning.Kid, "scheduled-signer"], [previousEncryption.Kid, "scheduled-recipient"],
            ["ES256", "RS256"], TimeSpan.FromSeconds(30));

        clock.Advance(retires - activates);
        await AssertCurrentAsync(previousSigning.Kid, previousEncryption.Kid,
            [previousSigning.Kid], [previousEncryption.Kid], ["RS256"], TimeSpan.FromMinutes(5));

        async Task AssertCurrentAsync(string? signer, string? recipient, string?[] signingKeys, string?[] encryptionKeys,
                                      string[] algorithms, TimeSpan freshness) {
            var instant = clock.GetUtcNow();
            Assert.Equal(signer, new JsonWebToken(await IssueAsync(tokens, instant, encrypt: false)).Kid);
            Assert.Equal(recipient, new JsonWebToken(await IssueAsync(tokens, instant, encrypt: true)).Kid);

            using var response = await client.GetAsync("/.well-known/jwks");
            response.EnsureSuccessStatusCode();
            Assert.Equal(freshness, response.Headers.CacheControl?.MaxAge);
            using var jwks = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(signingKeys, Kids(jwks, "sig"));
            Assert.Equal(encryptionKeys, Kids(jwks, "enc"));

            using var discovery = JsonDocument.Parse(await client.GetStringAsync(Endpoints.Discovery));
            Assert.Equal(algorithms, discovery.RootElement.GetProperty("id_token_signing_alg_values_supported").EnumerateArray()
                .Select(value => value.GetString()).Order(StringComparer.Ordinal));
        }
    }

    private static string?[] Kids(JsonDocument jwks, string use) => jwks.RootElement.GetProperty("keys").EnumerateArray()
        .Where(key => key.GetProperty("use").GetString() == use)
        .Select(key => key.GetProperty("kid").GetString()).Order(StringComparer.Ordinal).ToArray();

    private static async Task<string> IssueAsync(TokenService<SchemataSecurity> tokens, DateTimeOffset now, bool encrypt) {
        await using var signing = await tokens.BeginSigningAsync();
        return tokens.CreateToken(
            signing,
            signing.Signing,
            [new Claim("sub", "users/key-rotation")],
            now,
            now.AddHours(3),
            encrypt);
    }

    private static async Task<SchemataSecurity> ActiveAsync(
        ISecurityStore<SchemataSecurity> store,
        string parent,
        string usage
    ) {
        await foreach (var row in store.ListByParentAsync(parent, usage: usage, status: SecurityConstants.Statuses.Valid)) {
            return row;
        }

        throw new InvalidOperationException($"The initial {usage} key is missing.");
    }
}
