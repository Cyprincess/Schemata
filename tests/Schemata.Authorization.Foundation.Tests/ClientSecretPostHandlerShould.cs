using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

using Schemata.Authorization.Tests;

namespace Schemata.Authorization.Foundation.Tests;

public class ClientSecretPostHandlerShould
{
    private static readonly SchemataApplication TestApp = new() {
        Uid = Guid.NewGuid(), ClientId = "my-client", CanonicalName = "applications/my-client", 
    };

    private static ClientSecretPostAuthentication<SchemataApplication, SchemataSecurity> CreateHandler(
        Mock<IApplicationManager<SchemataApplication>>? managerMock = null,
        Mock<ISecurityStore<SchemataSecurity>>?         securities = null,
        Mock<ISecretVerifier>?                          verifier   = null
    ) {
        var mock     = managerMock ?? new Mock<IApplicationManager<SchemataApplication>>();
        securities ??= new();
        verifier   ??= new();
        var options = new SchemataAuthorizationOptions();
        return new(mock.Object, Options.Create(options), securities.Object, verifier.Object);
    }

    private static Mock<IApplicationManager<SchemataApplication>> MockManager() {
        var mock = new Mock<IApplicationManager<SchemataApplication>>();
mock.SetupTypedMetadata();
        mock.Setup(m => m.FindByClientIdAsync("my-client", It.IsAny<CancellationToken>())).ReturnsAsync(TestApp);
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

    private static Dictionary<string, List<string?>> Form(string clientId, string? secret) {
        var form = new Dictionary<string, List<string?>> { [Parameters.ClientId] = [clientId] };
        if (secret is not null) {
            form[Parameters.ClientSecret] = [secret];
        }

        return form;
    }

    [Fact]
    public async Task Authenticates_FromPostBody() {
        var manager                = MockManager();
        var (securities, verifier) = Credentials();
        var handler                = CreateHandler(manager, securities, verifier);

        var result = await handler.AuthenticateAsync(null, Form("my-client", "my-secret"), null,
                                                     CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("my-client", result.ClientId);
    }

    [Fact]
    public async Task Throws_WhenClientSecretEmpty() {
        var manager = MockManager();
        var handler = CreateHandler(manager);

        await Assert.ThrowsAsync<OAuthException>(() => handler.AuthenticateAsync(
                                                     null, Form("my-client", ""), null, CancellationToken.None));
    }

    [Fact]
    public async Task Throws_WhenClientSecretNull() {
        var manager = MockManager();
        var handler = CreateHandler(manager);

        await Assert.ThrowsAsync<OAuthException>(() => handler.AuthenticateAsync(
                                                     null, Form("my-client", null), null, CancellationToken.None));
    }

    [Fact]
    public async Task Throws_WhenBothEmpty() {
        var handler = CreateHandler();

        await Assert.ThrowsAsync<OAuthException>(() => handler.AuthenticateAsync(
                                                     null, Form("", ""), null, CancellationToken.None));
    }

    [Fact]
    public async Task ReturnsNull_WhenFormLacksClientId() {
        var handler = CreateHandler();

        // HTTP Basic authentication carries the client identity in the Authorization header.
        var result = await handler.AuthenticateAsync(null, new(), null, CancellationToken.None);

        Assert.Null(result);
    }
}
