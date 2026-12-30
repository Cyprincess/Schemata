using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Integration")]
public class TokenEndpointShould : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public TokenEndpointShould(WebAppFactory factory) {
        _factory = factory;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientCredentials_ReturnsPersistedCanonicalAccessToken(bool remote) {
        var remoteFactory = remote ? new WebAppFactory().WithRabbitMq() : null;
        await remoteFactory.RunAsync(async ct => {
            var factory = remoteFactory ?? _factory;
            using var client = factory.CreateClient();

            using var content = new FormUrlEncodedContent(new Dictionary<string, string> {
                ["grant_type"] = "client_credentials", ["client_id"] = "test-client", ["client_secret"] = "test-secret",
            });

            using var response = await client.PostAsync("/connect/token", content, ct).WaitAsync(BrokerPair.Timeout, ct);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            var root = json.RootElement;

            Assert.True(root.TryGetProperty("access_token", out var accessToken));
            Assert.Equal("Bearer", root.GetProperty("token_type").GetString());
            Assert.True(root.TryGetProperty("expires_in", out var expiresIn));
            Assert.True(expiresIn.GetInt32() > 0);
            Assert.False(root.TryGetProperty("id_token", out _));

            using var scope = factory.Services.CreateScope();
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AuthorizationDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync(ct);
            var token = await context.Tokens.SingleAsync(t => t.ReferenceId == accessToken.GetString(), ct);

            Assert.StartsWith("resource-", token.Name);
            Assert.NotEqual(token.ReferenceId, token.Name);
            Assert.Equal($"tokens/{token.Name}", token.CanonicalName);

            if (remote) {
                var broker = Assert.IsType<BrokerPair>(factory.Broker);
                var frame = Assert.Single(broker.Requests, f => f.RoutingKey == "authorization.v1.token");
                Assert.Equal(frame.DeliveryTag, await broker.WaitForAckAsync(frame.DeliveryTag, BrokerPair.Timeout, ct));
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidGrantType_ReturnsBadRequestWithUnsupportedGrantType(bool remote) {
        var remoteFactory = remote ? new WebAppFactory().WithRabbitMq() : null;
        await remoteFactory.RunAsync(async ct => {
            var factory = remoteFactory ?? _factory;
            using var client = factory.CreateClient();

            var content = new FormUrlEncodedContent(new Dictionary<string, string> {
                ["grant_type"] = "unsupported_grant", ["client_id"] = "test-client", ["client_secret"] = "test-secret",
            });

            using var response = await client.PostAsync("/connect/token", content, ct);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

            using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
            Assert.Equal("unsupported_grant_type", json.RootElement.GetProperty("error").GetString());
            Assert.False(json.RootElement.TryGetProperty("access_token", out _));
        });
    }

    [Theory]
    [InlineData(false, "test-client", "wrong-secret", HttpStatusCode.BadRequest)]
    [InlineData(true, "test-client", "wrong-secret", HttpStatusCode.BadRequest)]
    [InlineData(false, "unknown-client", "test-secret", HttpStatusCode.BadRequest)]
    [InlineData(false, "test-client", "", HttpStatusCode.Unauthorized)]
    public async Task Reject_Invalid_Form_Credentials_Without_Publishing_A_Token(
        bool remote, string clientId, string secret, HttpStatusCode expected
    ) {
        var factory = new WebAppFactory().WithRabbitMq(remote);
        await factory.RunAsync(async ct => {
            using var client = factory.CreateClient();

            using var content = new FormUrlEncodedContent(new Dictionary<string, string> {
                ["grant_type"] = "client_credentials", ["client_id"] = clientId, ["client_secret"] = secret,
            });

            using var response = await client.PostAsync("/connect/token", content, ct);

            Assert.Equal(expected, response.StatusCode);

            using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
            Assert.Equal("invalid_client", json.RootElement.GetProperty("error").GetString());
            Assert.False(json.RootElement.TryGetProperty("access_token", out _));

            using var scope = factory.Services.CreateScope();
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AuthorizationDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync(ct);
            Assert.False(await context.Tokens.AnyAsync(t => t.Type == "access_token", ct));
        });
    }
}
