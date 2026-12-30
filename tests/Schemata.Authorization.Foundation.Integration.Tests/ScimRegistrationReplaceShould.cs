using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Authorization.Foundation.Integration.Tests.Fixtures;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Entity.Repository;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;
using Schemata.Tests.AuthorizationScim;
using static Schemata.Tests.AuthorizationScim.ScimRequests;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class ScimRegistrationReplaceShould
{
    [Theory]
    [InlineData("EfCore")]
    [InlineData("LinqToDb")]
    public async Task Registration_Tokens_Cannot_Read_Or_Delete_A_Different_Provisioned_Client(string provider) {
        using var host = new AuthorizationScimHost<LogoutTestProgram>($"Provider{provider}");
        using var client = Client(host);
        var registered = await RegisterAsync(client, new() {
            ["token_endpoint_auth_method"] = ClientAuthMethods.ClientSecretPost,
            ["grant_types"] = new[] { GrantTypes.ClientCredentials, GrantTypes.AuthorizationCode },
            ["response_types"] = new[] { ResponseTypes.Code },
            ["redirect_uris"] = new[] { "https://localhost/callback" },
            ["client_name"] = "DCR Application",
            ["scope"] = "openid api",
        });
        Assert.Equal(HttpStatusCode.Created, registered.Status);
        var clientId = registered.Json().GetProperty("client_id").GetString()!;
        var registrationToken = registered.Json().GetProperty("registration_access_token").GetString()!;

        using (var scope = host.Services.CreateScope()) {
            var application = await scope.ServiceProvider.GetRequiredService<IApplicationManager<ProviderApplication>>().FindByClientIdAsync(clientId);
            Assert.NotNull(application);
            var replacement = ValidBody("SCIM renamed", "dcr-external");
            replacement["tokenEndpointAuthMethod"] = ClientAuthMethods.ClientSecretPost;
            replacement["grantTypes"] = new[] { GrantTypes.ClientCredentials, GrantTypes.AuthorizationCode };
            replacement["scope"] = "openid api";
            replacement[AuthorizationSchema] = new { permissions = new[] { "e:/Connect/Token" } };
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Put, $"{Applications}/{application.Uid}", replacement, privileged: true)).Status);
        }

        var otherRegistration = await RegisterAsync(client, new() {
            ["token_endpoint_auth_method"] = ClientAuthMethods.None,
            ["grant_types"] = new[] { GrantTypes.AuthorizationCode },
            ["response_types"] = new[] { ResponseTypes.Code },
            ["redirect_uris"] = new[] { "https://localhost/other-callback" },
            ["client_name"] = "Other DCR Application",
        });
        Assert.Equal(HttpStatusCode.Created, otherRegistration.Status);
        var otherId = otherRegistration.Json().GetProperty("client_id").GetString()!;
        var otherToken = otherRegistration.Json().GetProperty("registration_access_token").GetString()!;

        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Delete }) {
            var forbidden = await RequestRegistrationAsync(client, method, clientId, otherToken);
            Assert.Equal(HttpStatusCode.Unauthorized, forbidden.Status);
            var challenge = Assert.Single(forbidden.Challenges);
            Assert.Equal("Bearer", challenge.Scheme);
            Assert.Equal("error=\"invalid_token\"", challenge.Parameter);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await RequestRegistrationAsync(client, HttpMethod.Delete, otherId, otherToken)).Status);
        using (var verification = host.Services.CreateScope()) {
            var services = verification.ServiceProvider;
            Assert.Null(await services.GetRequiredService<IApplicationManager<ProviderApplication>>().FindByClientIdAsync(otherId));
            Assert.Equal(0, await services.GetRequiredService<IRepository<SchemataToken>>()
                .CountAsync(query => query.Where(token => token.ReferenceId == otherToken)));
        }

        var stillOwned = await RequestRegistrationAsync(client, HttpMethod.Get, clientId, registrationToken);
        Assert.Equal(HttpStatusCode.OK, stillOwned.Status);
        Assert.Equal("SCIM renamed", stillOwned.Json().GetProperty("client_name").GetString());
    }

    [Fact]
    public async Task Registration_Veto_Rolls_Back_Replacement_And_Post_Commit_Failure_Does_Not_Claim_Rejection() {
        using var host = new AuthorizationScimHost<LogoutTestProgram>("ProviderEfCoreRegistrationVeto");
        using var client = Client(host);
        var registered = await RegisterAsync(client, new() {
            ["token_endpoint_auth_method"] = ClientAuthMethods.ClientSecretPost,
            ["grant_types"] = new[] { GrantTypes.AuthorizationCode },
            ["response_types"] = new[] { ResponseTypes.Code },
            ["redirect_uris"] = new[] { "https://localhost/callback" },
            ["client_name"] = "Original",
            ["jwks_uri"] = "https://localhost/jwks-original",
        });
        Assert.Equal(HttpStatusCode.Created, registered.Status);
        var clientId = registered.Json().GetProperty("client_id").GetString()!;
        var rat = registered.Json().GetProperty("registration_access_token").GetString()!;

        Guid uid;
        string? parent;
        string? originalCredential;
        using (var scope = host.Services.CreateScope()) {
            var services = scope.ServiceProvider;
            var application = await services.GetRequiredService<IApplicationManager<ProviderApplication>>().FindByClientIdAsync(clientId);
            Assert.NotNull(application);
            uid = application.Uid;
            parent = application.CanonicalName;
            Assert.NotNull(parent);
            var secret = await services.GetRequiredService<IRepository<SchemataSecurity>>().SingleOrDefaultAsync(q =>
                q.Where(row => row.Parent == parent && row.Kind == SecurityConstants.Kinds.Password));
            Assert.NotNull(secret);
            Assert.Equal(SecurityConstants.Statuses.Valid, secret.Status);
            originalCredential = secret.Value;
        }
        var binding = ValidBody("Original", "original-key");
        binding["tokenEndpointAuthMethod"] = ClientAuthMethods.ClientSecretPost;
        binding["jwksUri"] = "https://localhost/jwks-original";
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Put, $"{Applications}/{uid}", binding, privileged: true)).Status);

        async Task<Response> ReplaceAsync(string label) {
            using var message = new HttpRequestMessage(HttpMethod.Put, $"/connect/register/{clientId}") {
                Content = new StringContent(JsonSerializer.Serialize(new {
                    client_id = clientId, client_name = label, token_endpoint_auth_method = ClientAuthMethods.None,
                    redirect_uris = new[] { "https://localhost/callback" }, grant_types = new[] { GrantTypes.AuthorizationCode },
                    response_types = new[] { ResponseTypes.Code }, jwks_uri = "https://localhost/jwks-replaced",
                }), Encoding.UTF8, "application/json"),
            };
            message.Headers.Authorization = new("Bearer", rat);
            using var response = await client.SendAsync(message);
            return new(response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        var rejected = await ReplaceAsync("Vetoed");
        Assert.Equal(HttpStatusCode.BadRequest, rejected.Status);
        Assert.Equal("invalid_client_metadata", rejected.Json().GetProperty("error").GetString());
        var scim = await SendAsync(client, HttpMethod.Get, $"{Applications}/{uid}");
        Assert.Equal("Original", scim.Json().GetProperty("clientName").GetString());
        Assert.Equal("https://localhost/jwks-original", scim.Json().GetProperty("jwksUri").GetString());
        Assert.Equal("original-key", scim.Json().GetProperty("externalId").GetString());
        using (var scope = host.Services.CreateScope()) {
            var services = scope.ServiceProvider;
            var secret = await services.GetRequiredService<IRepository<SchemataSecurity>>().SingleOrDefaultAsync(q =>
                q.Where(row => row.Parent == parent && row.Kind == SecurityConstants.Kinds.Password));
            Assert.NotNull(secret);
            Assert.Equal(originalCredential, secret.Value);
            Assert.Equal(SecurityConstants.Statuses.Valid, secret.Status);
            var current = await services.GetRequiredService<IRepository<SchemataToken>>()
                .SingleOrDefaultAsync(q => q.Where(token => token.ReferenceId == rat));
            Assert.Equal(TokenStatuses.Valid, current?.Status);
        }

        var failed = await ReplaceAsync("Confirmed commit");
        Assert.Equal(HttpStatusCode.InternalServerError, failed.Status);
        using var verification = host.Services.CreateScope();
        var stored = await verification.ServiceProvider.GetRequiredService<IApplicationManager<ProviderApplication>>().FindByClientIdAsync(clientId);
        Assert.Equal("Confirmed commit", stored?.ClientName);
        Assert.Equal(ClientAuthMethods.None, stored?.TokenEndpointAuthMethod);
        var predecessor = await verification.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>()
            .SingleOrDefaultAsync(q => q.Where(token => token.ReferenceId == rat));
        Assert.Equal(TokenStatuses.Redeemed, predecessor?.Status);
    }
}
