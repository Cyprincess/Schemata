using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Authorization.Tests;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public class DiscoveryClientAuthShould
{
    // Mirrors the options wired by SchemataJsonSerializerFeature so assertions cover the real wire.
    private static readonly JsonSerializerOptions WireOptions = new() {
        DictionaryKeyPolicy    = JsonNamingPolicy.SnakeCaseLower,
        PropertyNamingPolicy   = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly string[] SymmetricSigningAlgorithms =
        [SigningAlgorithms.HmacSha256, SigningAlgorithms.HmacSha384, SigningAlgorithms.HmacSha512];

    private static readonly string[] AsymmetricSigningAlgorithms = [
        SigningAlgorithms.RsaSha256,
        SigningAlgorithms.RsaSha384,
        SigningAlgorithms.RsaSha512,
        SigningAlgorithms.RsaPssSha256,
        SigningAlgorithms.RsaPssSha384,
        SigningAlgorithms.RsaPssSha512,
        SigningAlgorithms.EcdsaSha256,
        SigningAlgorithms.EcdsaSha384,
        SigningAlgorithms.EcdsaSha512,
    ];

    [Fact]
    public async Task Advertises_Secret_Methods_And_No_Assertion_Algorithms_By_Default() {
        var (document, wire) = await DiscoverAsync();

        AssertSet(
            [ClientAuthMethods.ClientSecretBasic, ClientAuthMethods.ClientSecretPost, ClientAuthMethods.None],
            document.TokenEndpointAuthMethodsSupported);
        Assert.False(wire.TryGetProperty("token_endpoint_auth_signing_alg_values_supported", out _));
    }

    [Fact]
    public async Task Advertises_Assertion_Methods_And_Unioned_Algorithms_When_Both_Assertion_Methods_Enabled() {
        var (document, wire) = await DiscoverAsync(options => {
            options.AllowedClientAuthMethods.Add(ClientAuthMethods.ClientSecretJwt);
            options.AllowedClientAuthMethods.Add(ClientAuthMethods.PrivateKeyJwt);
        });

        AssertSet(
            [
                ClientAuthMethods.ClientSecretBasic,
                ClientAuthMethods.ClientSecretPost,
                ClientAuthMethods.None,
                ClientAuthMethods.ClientSecretJwt,
                ClientAuthMethods.PrivateKeyJwt,
            ],
            document.TokenEndpointAuthMethodsSupported);
        AssertSet(
            [..SymmetricSigningAlgorithms, ..AsymmetricSigningAlgorithms],
            document.TokenEndpointAuthSigningAlgValuesSupported);
        Assert.Equal(
            12,
            wire.GetProperty("token_endpoint_auth_signing_alg_values_supported").GetArrayLength());
    }

    [Fact]
    public async Task Advertises_None_And_No_Assertion_Algorithms_When_An_Installed_Assertion_Method_Is_Disallowed() {
        var (document, wire) = await DiscoverAsync(true, options => {
            options.AllowedClientAuthMethods.Clear();
            options.AllowedClientAuthMethods.Add(ClientAuthMethods.None);
        }, [ClientAuthMethods.None, ClientAuthMethods.ClientSecretJwt]);

        Assert.Equal([ClientAuthMethods.None], document.TokenEndpointAuthMethodsSupported);
        var method = Assert.Single(wire.GetProperty("token_endpoint_auth_methods_supported").EnumerateArray());
        Assert.Equal(ClientAuthMethods.None, method.GetString());
        Assert.False(wire.TryGetProperty("token_endpoint_auth_signing_alg_values_supported", out _));
    }

    [Fact]
    public async Task Advertises_Symmetric_Algorithms_Only_When_Only_Client_Secret_Jwt_Enabled() {
        var (document, wire) = await DiscoverAsync(
            options => options.AllowedClientAuthMethods.Add(ClientAuthMethods.ClientSecretJwt));

        AssertSet(SymmetricSigningAlgorithms, document.TokenEndpointAuthSigningAlgValuesSupported);
        AssertSet(SymmetricSigningAlgorithms, wire.GetProperty("token_endpoint_auth_signing_alg_values_supported").EnumerateArray().Select(value => value.GetString()!).ToList());
    }

    [Fact]
    public async Task Advertises_Asymmetric_Algorithms_Only_When_Only_Private_Key_Jwt_Enabled() {
        var (document, wire) = await DiscoverAsync(
            options => options.AllowedClientAuthMethods.Add(ClientAuthMethods.PrivateKeyJwt));

        AssertSet(AsymmetricSigningAlgorithms, document.TokenEndpointAuthSigningAlgValuesSupported);
        AssertSet(AsymmetricSigningAlgorithms, wire.GetProperty("token_endpoint_auth_signing_alg_values_supported").EnumerateArray().Select(value => value.GetString()!).ToList());
    }

    [Fact]
    public async Task Oidc_True_With_Empty_Store_Throws_ServerError() {
        var services = new ServiceCollection();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDiscoveryAdvisor, AdviceDiscoveryBase>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDiscoveryAdvisor, AdviceDiscoveryClientAuthentication<SchemataApplication>>());
        services.AddSingleton<IOptions<SchemataAuthorizationOptions>>(Options.Create(new SchemataAuthorizationOptions()));
        await using var provider = services.BuildServiceProvider();

        var scopes = new Mock<IScopeManager<SchemataScope>>();
        scopes.Setup(s => s.ListAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
              .Returns(ToAsync());

        var handler = new DiscoveryHandler<SchemataScope, SchemataSecurity>(
            Options.Create(new SchemataAuthorizationOptions()),
            TestSecurityKeys.CreateTokenService(new() { Issuer = "https://op.example.com/connect" }, seed: false),
            scopes.Object);

        var advice = new AdviceContext(provider);
        var ex = await Assert.ThrowsAsync<OAuthException>(() =>
            handler.GetDiscoveryDocumentAsync("https://op.example.com/connect", true, advice, CancellationToken.None));
        Assert.Equal(OAuthErrors.ServerError, ex.Status);
    }

    [Fact]
    public async Task Oidc_False_With_Empty_Store_Returns_Document_Without_IdToken_Algorithms_Or_Scopes() {
        var (document, wire) = await DiscoverAsync(false);

        Assert.Null(document.IdTokenSigningAlgValuesSupported);
        Assert.Null(document.ScopesSupported);
        Assert.False(wire.TryGetProperty("id_token_signing_alg_values_supported", out _));
        Assert.False(wire.TryGetProperty("scopes_supported", out _));
    }

    [Fact]
    public async Task Require_Usable_Rs256_For_Oidc_Without_Imposing_It_On_OAuth() {
        var options = new SchemataAuthorizationOptions { Issuer = "https://op.example" };
        var service = TestSecurityKeys.CreateTokenService(options, algorithm: SecurityConstants.Algorithms.P256);
        var scopes = new Mock<IScopeManager<SchemataScope>>();
        scopes.Setup(s => s.ListAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>())).Returns(ToAsync());
        var handler = new DiscoveryHandler<SchemataScope, SchemataSecurity>(Options.Create(options), service, scopes.Object);
        using var provider = new ServiceCollection().BuildServiceProvider();
        var advice = new AdviceContext(provider);
        var error = await Assert.ThrowsAsync<OAuthException>(() => handler.GetDiscoveryDocumentAsync(options.Issuer, true, advice, default));
        Assert.Equal(OAuthErrors.ServerError, error.Status);
        var oauth = await handler.GetDiscoveryDocumentAsync(options.Issuer, false, advice, default);
        Assert.Equal(new[] { SigningAlgorithms.EcdsaSha256 }, Assert.IsType<DiscoveryDocument>(oauth.Data).IdTokenSigningAlgValuesSupported);
    }

    [Fact]
    public async Task Omit_Allowed_But_Uninstalled_Client_Authentication_Methods() {
        var (document, wire) = await DiscoverAsync(true,
            options => options.AllowedClientAuthMethods.Add(ClientAuthMethods.PrivateKeyJwt),
            [ClientAuthMethods.None]);

        Assert.Equal([ClientAuthMethods.None], document.TokenEndpointAuthMethodsSupported);
        Assert.Null(document.TokenEndpointAuthSigningAlgValuesSupported);
        var method = Assert.Single(wire.GetProperty("token_endpoint_auth_methods_supported").EnumerateArray());
        Assert.Equal(ClientAuthMethods.None, method.GetString());
        Assert.False(wire.TryGetProperty("token_endpoint_auth_signing_alg_values_supported", out _));
    }

    [Fact]
    public async Task Omit_Empty_Client_Authentication_Capabilities() {
        var (document, wire) = await DiscoverAsync(true, installedMethods: []);

        Assert.Null(document.TokenEndpointAuthMethodsSupported);
        Assert.Null(document.TokenEndpointAuthSigningAlgValuesSupported);
        Assert.False(wire.TryGetProperty("token_endpoint_auth_methods_supported", out _));
        Assert.False(wire.TryGetProperty("token_endpoint_auth_signing_alg_values_supported", out _));
    }

    [Fact]
    public async Task Omit_IdToken_Encryption_Metadata_In_Pure_OAuth_Discovery_And_Emit_In_Oidc() {
        var options = new SchemataAuthorizationOptions { Issuer = "https://op.example.com/connect" };
        options.SupportedIdTokenEncryptionAlgorithms.Add(EncryptionAlgorithms.RsaOaep256);

        var services = new ServiceCollection();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDiscoveryAdvisor, AdviceDiscoveryBase>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDiscoveryAdvisor, AdviceDiscoveryIdTokenEncryption>());
        services.AddSingleton(Options.Create(options));
        await using var provider = services.BuildServiceProvider();

        var scopes = new Mock<IScopeManager<SchemataScope>>();
        scopes.Setup(s => s.ListAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
              .Returns(ToAsync());

        var store = new TestSecurityStore();
        TestSecurityKeys.AddSigningRow(store, options.Issuer);
        var handler = new DiscoveryHandler<SchemataScope, SchemataSecurity>(
            Options.Create(options),
            TestSecurityKeys.CreateTokenService(options, store, seed: false),
            scopes.Object);

        var oauthResult = await handler.GetDiscoveryDocumentAsync(options.Issuer, false, new(provider), CancellationToken.None);
        var oauthDoc = Assert.IsType<DiscoveryDocument>(oauthResult.Data);
        Assert.Null(oauthDoc.IdTokenEncryptionAlgValuesSupported);
        Assert.Null(oauthDoc.IdTokenEncryptionEncValuesSupported);

        var oidcResult = await handler.GetDiscoveryDocumentAsync(options.Issuer, true, new(provider), CancellationToken.None);
        var oidcDoc = Assert.IsType<DiscoveryDocument>(oidcResult.Data);
        Assert.NotNull(oidcDoc.IdTokenEncryptionAlgValuesSupported);
        Assert.Contains(EncryptionAlgorithms.RsaOaep, oidcDoc.IdTokenEncryptionAlgValuesSupported);
        Assert.Contains(EncryptionAlgorithms.RsaOaep256, oidcDoc.IdTokenEncryptionAlgValuesSupported);
        Assert.NotNull(oidcDoc.IdTokenEncryptionEncValuesSupported);
        Assert.Contains(ContentEncryptionAlgorithms.Aes128CbcHmacSha256, oidcDoc.IdTokenEncryptionEncValuesSupported);
    }

    private static async Task<(DiscoveryDocument Document, JsonElement Wire)> DiscoverAsync(
        Action<SchemataAuthorizationOptions>? configure = null
    ) {
        return await DiscoverAsync(true, configure);
    }

    private static async Task<(DiscoveryDocument Document, JsonElement Wire)> DiscoverAsync(
        bool                                  oidc,
        Action<SchemataAuthorizationOptions>? configure = null,
        string[]?                            installedMethods = null
    ) {
        var options = new SchemataAuthorizationOptions { Issuer = "https://op.example.com/connect" };
        configure?.Invoke(options);

        var services = new ServiceCollection();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDiscoveryAdvisor, AdviceDiscoveryBase>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDiscoveryAdvisor, AdviceDiscoveryClientAuthentication<SchemataApplication>>());
        services.AddSingleton<IOptions<SchemataAuthorizationOptions>>(Options.Create(options));
        foreach (var method in installedMethods ?? [
            ClientAuthMethods.ClientSecretBasic, ClientAuthMethods.ClientSecretPost, ClientAuthMethods.None,
            ClientAuthMethods.ClientSecretJwt, ClientAuthMethods.PrivateKeyJwt,
        ]) {
            var authenticator = new Mock<IClientAuthentication<SchemataApplication>>();
            authenticator.SetupGet(a => a.Method).Returns(method);
            services.AddSingleton(authenticator.Object);
        }
        await using var provider = services.BuildServiceProvider();

        var scopes = new Mock<IScopeManager<SchemataScope>>();
        scopes.Setup(s => s.ListAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
              .Returns(ToAsync());

        var store = new TestSecurityStore();
        if (oidc) TestSecurityKeys.AddSigningRow(store, options.Issuer);

        var handler = new DiscoveryHandler<SchemataScope, SchemataSecurity>(Options.Create(options), TestSecurityKeys.CreateTokenService(options, store, seed: false), scopes.Object);

        var advice = new AdviceContext(provider);
        var       result  = await handler.GetDiscoveryDocumentAsync("https://op.example.com/connect", oidc, advice, CancellationToken.None);

        var json = JsonSerializer.Serialize(result.Data, WireOptions);
        using var wire = JsonDocument.Parse(json);

        return (Assert.IsType<DiscoveryDocument>(result.Data), wire.RootElement.Clone());
    }

    private static async IAsyncEnumerable<SchemataScope> ToAsync(params SchemataScope[] rows) {
        foreach (var row in rows) {
            yield return row;
            await Task.CompletedTask;
        }
    }

    private static void AssertSet(string[] expected, List<string>? actual) {
        Assert.NotNull(actual);
        Assert.Equal(
            expected.Order(StringComparer.Ordinal),
            actual.Order(StringComparer.Ordinal));
    }
}
