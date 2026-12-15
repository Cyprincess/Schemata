using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions;
using Schemata.Abstractions.Errors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Tests;

public class ClientAuthMethodConstraintShould
{
    private static SchemataApplication CreateApp(string? method = null) {
        return new() {
            Uid                     = Guid.NewGuid(),
            ClientId                = "my-client",
            CanonicalName           = "applications/my-client",
            
            TokenEndpointAuthMethod = method,
        };
    }

    private static Mock<IApplicationManager<SchemataApplication>> MockManager(SchemataApplication app) {
        var mock = new Mock<IApplicationManager<SchemataApplication>>();
mock.SetupTypedMetadata();
        mock.Setup(m => m.FindByClientIdAsync(app.ClientId!, It.IsAny<CancellationToken>())).ReturnsAsync(app);
        return mock;
    }
    private static (Mock<ISecurityStore<SchemataSecurity>> Securities, Mock<ISecretVerifier> Verifier) Credentials() {
        var securities = new Mock<ISecurityStore<SchemataSecurity>>();
        securities
            .Setup(s => s.ListByParentAsync(
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Returns(Enumerate(new SchemataSecurity {
                Uid       = Guid.NewGuid(),
                Parent    = "applications/my-client",
                Kind      = SecurityConstants.Kinds.Password,
                Usage     = SecurityConstants.Usages.Authentication,
                Algorithm = SecurityConstants.Algorithms.Pbkdf2,
                Status    = SecurityConstants.Statuses.Valid,
                Value     = "stored-hash",
            }));

        var verifier = new Mock<ISecretVerifier>();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<SchemataSecurity>(), "my-secret", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        return (securities, verifier);
    }

    private static async IAsyncEnumerable<SchemataSecurity> Enumerate(params SchemataSecurity[] rows) {
        foreach (var row in rows) {
            yield return row;
        }
    }

    private static Dictionary<string, List<string?>> BasicHeader(string value) {
        return new() { ["Authorization"] = [value] };
    }

    private static string Encode(string raw) { return "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(raw)); }

    private static ClientAuthenticationService<SchemataApplication> CreateService(
        Mock<IApplicationManager<SchemataApplication>> manager,
        params Mock<IClientAuthentication<SchemataApplication>>[] extra
    ) {
        var options                = Options.Create(new SchemataAuthorizationOptions());
        var (securities, verifier) = Credentials();
        var authenticators         = new List<IClientAuthentication<SchemataApplication>> {
            new ClientSecretBasicAuthentication<SchemataApplication, SchemataSecurity>(manager.Object, options, securities.Object, verifier.Object),
            new ClientSecretPostAuthentication<SchemataApplication, SchemataSecurity>(manager.Object, options, securities.Object, verifier.Object),
            new NoneAuthentication<SchemataApplication>(manager.Object, options),
        };
        foreach (var mock in extra) {
            authenticators.Add(mock.Object);
        }

        return new(authenticators, new(), manager.Object);
    }

    [Fact]
    public async Task Identify_Native_Shared_Secret_Without_Confidential_Proof() {
        var app = CreateApp(ClientAuthMethods.ClientSecretBasic);
        app.ApplicationType = ApplicationTypes.Native;
        var service = CreateService(MockManager(app));
        var result = await service.AuthenticateAsync(null, null, BasicHeader(Encode("my-client:my-secret")), CancellationToken.None);
        Assert.Same(app, result?.Application);
        Assert.False(result?.Authenticated);
    }

    [Fact]
    public async Task Reject_Basic_For_Client_Registered_With_Private_Key_Jwt() {
        var app     = CreateApp(ClientAuthMethods.PrivateKeyJwt);
        var manager = MockManager(app);
        var service = CreateService(manager);
        var headers = BasicHeader(Encode("my-client:my-secret"));

        var ex = await Assert.ThrowsAsync<OAuthException>(
            () => service.AuthenticateAsync(null, null, headers, CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidClient, ex.Status);
        Assert.Equal(401,                       ex.Code);
        Assert.Equal(
            LocalizedMessageFormatter.FormatInvariant(AuthorizationResources.UNAUTHORIZED_CLIENT_AUTH_METHOD), ex.Message);
    }

    [Fact]
    public async Task Allow_Basic_When_Token_Endpoint_Auth_Method_Is_Null() {
        var app     = CreateApp();
        var manager = MockManager(app);
        var service = CreateService(manager);
        var headers = BasicHeader(Encode("my-client:my-secret"));

        var result = await service.AuthenticateAsync(null, null, headers, CancellationToken.None);

        Assert.Same(app, result?.Application);
        Assert.Equal(ClientAuthMethods.ClientSecretBasic, result?.Method);
        Assert.True(result?.Authenticated);
    }

    [Fact]
    public async Task Reject_Request_Presenting_Basic_And_Assertion_Together() {
        var app     = CreateApp();
        var manager = MockManager(app);

        var assertion = new Mock<IClientAuthentication<SchemataApplication>>();
        assertion.Setup(a => a.Method).Returns(ClientAuthMethods.PrivateKeyJwt);
        assertion
            .Setup(a => a.AuthenticateAsync(
                null,
                It.Is<Dictionary<string, List<string?>>?>(
                    form => form != null
                         && form.ContainsKey(Parameters.ClientAssertionType)
                         && form.ContainsKey(Parameters.ClientAssertion)),
                It.IsAny<Dictionary<string, List<string?>>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(app);

        var service = CreateService(manager, assertion);
        var headers = BasicHeader(Encode("my-client:my-secret"));
        var form    = new Dictionary<string, List<string?>> {
            [Parameters.ClientAssertionType] = [ClientAssertionTypes.JwtBearer],
            [Parameters.ClientAssertion]     = ["jwt-assertion"],
        };

        var ex = await Assert.ThrowsAsync<OAuthException>(
            () => service.AuthenticateAsync(null, form, headers, CancellationToken.None));

        // A client assertion mixed with another credential keeps the assertion-specific
        // invalid_client category per RFC 7521 §4.2.1, with the 401 that carries a challenge.
        Assert.Equal(OAuthErrors.InvalidClient, ex.Status);
        Assert.Equal(401,                       ex.Code);
    }

    [Fact]
    public async Task Authenticate_Basic_Without_Body_Client_Id_Verifies_Secret() {
        var app     = CreateApp(ClientAuthMethods.ClientSecretBasic);
        var manager = MockManager(app);
        var service = CreateService(manager);

        // No body client_id exists: the rebuilt form omits the field entirely, and the Basic
        // header alone both presents the mechanism and identifies the client.
        var result = await service.AuthenticateAsync(null, ClientAuthenticationForm.Build(null, null), BasicHeader(Encode("my-client:my-secret")), CancellationToken.None);

        Assert.Same(app, result?.Application);
        Assert.Equal(ClientAuthMethods.ClientSecretBasic, result?.Method);
        Assert.True(result?.Authenticated);
    }

    [Fact]
    public async Task Authenticate_Client_Identification_Alone_Is_Not_Authenticated() {
        var app     = CreateApp(ClientAuthMethods.None);
        var manager = MockManager(app);
        var service = CreateService(manager);

        var result = await service.AuthenticateAsync(null, ClientAuthenticationForm.Build("my-client", null), null, CancellationToken.None);

        // none identification locates the public client without proving any credential: a
        // grant demanding confidential authority must not admit it.
        Assert.Same(app, result?.Application);
        Assert.Equal(ClientAuthMethods.None, result?.Method);
        Assert.False(result?.Authenticated);
    }

    [Fact]
    public async Task Reject_Genuinely_Multiple_Presented_Credentials_Basic_And_Posted_Secret() {
        var app     = CreateApp();
        var manager = MockManager(app);
        var service = CreateService(manager);

        var ex = await Assert.ThrowsAsync<OAuthException>(
            () => service.AuthenticateAsync(null, ClientAuthenticationForm.Build("my-client", "my-secret"), BasicHeader(Encode("my-client:my-secret")), CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidRequest, ex.Status);
        Assert.Equal(LocalizedMessageFormatter.FormatInvariant(AuthorizationResources.MULTIPLE_CLIENT_AUTH_METHODS), ex.Message);
    }

    [Fact]
    public async Task Reject_Missing_Client_Identity_With_WwwAuthenticate_Eligible_Status() {
        var app     = CreateApp();
        var manager = MockManager(app);
        var service = CreateService(manager);

        var ex = await Assert.ThrowsAsync<OAuthException>(
            () => service.AuthenticateAsync(null, ClientAuthenticationForm.Build(null, null), null, CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidClient, ex.Status);
        Assert.Equal(401,                       ex.Code);
    }

    [Fact]
    public void Register_Assertion_Channel_Metadata_Constants() {
        Assert.Equal("client_secret_jwt", ClientAuthMethods.ClientSecretJwt);
        Assert.Equal("private_key_jwt",   ClientAuthMethods.PrivateKeyJwt);
        Assert.Equal("none",              ClientAuthMethods.None);

        Assert.Equal("client_assertion_type", Parameters.ClientAssertionType);
        Assert.Equal("client_assertion",      Parameters.ClientAssertion);

        Assert.Equal(
            "urn:ietf:params:oauth:client-assertion-type:jwt-bearer", ClientAssertionTypes.JwtBearer);
    }
}
