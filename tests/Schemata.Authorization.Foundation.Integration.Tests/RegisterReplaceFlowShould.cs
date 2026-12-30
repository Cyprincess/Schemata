using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Queries;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Dispatch;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

/// <summary>
///     RFC 7592 §2.2 replace over real HTTP: a PUT shares the create path's effective policy —
///     trusted software statements, registration advisors, and protocol-shaped errors — while a
///     replace never merges: omitted writable metadata clears instead of retaining old values.
/// </summary>
public class RegisterReplaceFlowShould(WebAppFactory factory) : IClassFixture<WebAppFactory>
{
    [Theory]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task Return_405_For_Disabled_Management_Methods_While_Read_Remains(string method) {
        using var host = factory.WithEnvironment("RegistrationReadOnly");
        using var client = host.CreateClient();
        var (clientId, rat, _) = await RegisterAsync(client, new() { ["redirect_uris"] = new[] { "https://rp.example/cb" } });
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/connect/register/{clientId}") {
            Content = JsonContent.Create(new { client_id = clientId }),
        };
        request.Headers.Authorization = new("Bearer", rat);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        using var read = new HttpRequestMessage(HttpMethod.Get, $"/connect/register/{clientId}");
        read.Headers.Authorization = new("Bearer", rat);
        using var readable = await client.SendAsync(read);
        Assert.Equal(HttpStatusCode.OK, readable.StatusCode);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Fail_Local_Dispatch_When_The_Write_Features_Are_Not_Installed() {
        using var host = factory.WithEnvironment("RegistrationReadOnly");
        using var client = host.CreateClient();
        var (clientId, rat, _) = await RegisterAsync(client, new() { ["redirect_uris"] = new[] { "https://rp.example/cb" } });

        using var scope = host.Services.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => dispatcher.SendAsync<RegisterReplaceQuery, RegistrationResponse?>(new(clientId, new(), rat)));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => dispatcher.SendAsync<RegisterDeleteQuery, bool>(new(clientId, rat)));
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Serve_The_Full_Management_Surface_Under_A_Reversed_Feature_Order() {
        using var host = factory.WithEnvironment("ReversedRegistration");
        using var client = host.CreateClient();
        var (clientId, rat, _) = await RegisterAsync(client, new() { ["redirect_uris"] = new[] { "https://rp.example/cb" } });

        var replaced = await ReplaceAsync(client, clientId, new() {
            ["client_id"] = clientId, ["redirect_uris"] = new[] { "https://rp.example/cb" }, ["client_name"] = "Reversed",
        }, rat);
        Assert.Equal(HttpStatusCode.OK, replaced.Status);

        using var delete = new HttpRequestMessage(HttpMethod.Delete, $"/connect/register/{clientId}");
        delete.Headers.Authorization = new("Bearer", rat);
        using var deleted = await client.SendAsync(delete);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        using var read = new HttpRequestMessage(HttpMethod.Get, $"/connect/register/{clientId}");
        read.Headers.Authorization = new("Bearer", rat);
        using var gone = await client.SendAsync(read);
        Assert.Equal(HttpStatusCode.Unauthorized, gone.StatusCode);
    }

    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData("Testing", "configured-salt")]
    [InlineData("Native", null)]
    public async Task Reject_Pairwise_Provisioning_When_The_Capability_Is_Not_Operational(string environment, string? salt) {
        using var host = factory.WithEnvironment(environment)
                                .WithServices(services => services.PostConfigure<SchemataAuthorizationOptions>(o => o.PairwiseSalt = salt));
        using var client = host.CreateClient();

        using var discovery = JsonDocument.Parse(await client.GetStringAsync("/.well-known/openid-configuration"));
        Assert.Equal(SubjectTypes.Public,
            Assert.Single(discovery.RootElement.GetProperty("subject_types_supported").EnumerateArray()).GetString());

        var metadata = new Dictionary<string, object?> {
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
            ["subject_type"] = SubjectTypes.Pairwise,
        };
        var create = await PostRawAsync(client, metadata);
        Assert.Equal(HttpStatusCode.BadRequest, create.Status);
        using var createError = JsonDocument.Parse(create.Body);
        Assert.Equal(OAuthErrors.InvalidClientMetadata, createError.RootElement.GetProperty("error").GetString());

        metadata["subject_type"] = SubjectTypes.Public;
        var (clientId, rat, _) = await RegisterAsync(client, metadata);
        metadata["client_id"] = clientId;
        metadata["subject_type"] = SubjectTypes.Pairwise;
        var replace = await ReplaceAsync(client, clientId, metadata, rat);
        Assert.Equal(HttpStatusCode.BadRequest, replace.Status);
        using var replaceError = JsonDocument.Parse(replace.Body);
        Assert.Equal(OAuthErrors.InvalidClientMetadata, replaceError.RootElement.GetProperty("error").GetString());

        using var scope = host.Services.CreateScope();
        var apps = scope.ServiceProvider.GetRequiredService<IApplicationManager<SchemataApplication>>();
        var managed = new SchemataApplication { Name = "unsupported-pairwise", ClientId = "unsupported-pairwise",
            RedirectUris = ["https://rp.example/cb"], SubjectType = SubjectTypes.Pairwise };
        var error = await Assert.ThrowsAsync<OAuthException>(() => apps.CreateAsync(managed));
        Assert.Equal(OAuthErrors.InvalidClientMetadata, error.Status);
        Assert.Null(await apps.FindByClientIdAsync("unsupported-pairwise"));
        var unchanged = await apps.FindByClientIdAsync(clientId);
        Assert.NotNull(unchanged);
        Assert.Equal(SubjectTypes.Public, unchanged.SubjectType);
        unchanged.SubjectType = SubjectTypes.Pairwise;
        var update = await Assert.ThrowsAsync<OAuthException>(() => apps.UpdateAsync(unchanged));
        Assert.Equal(OAuthErrors.InvalidClientMetadata, update.Status);
        Assert.Equal(SubjectTypes.Public, (await apps.FindByClientIdAsync(clientId))?.SubjectType);
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Refuse_Issuance_When_An_Existing_Pairwise_Client_Has_No_Projection() {
        using var host = factory.WithEnvironment("Testing");
        using var scope = host.Services.CreateScope();
        var services = scope.ServiceProvider;
        await using (var repository = services.GetRequiredService<IRepository<SchemataApplication>>()) {
            await repository.AddAsync(new() {
                ClientId = "imported-pairwise", Name = "imported-pairwise", SubjectType = SubjectTypes.Pairwise,
                RedirectUris = ["https://rp.example/cb"],
            });
            await repository.CommitAsync();
        }

        var issuer = services.GetRequiredService<IAuthorizationSignInService>();
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new(IdentityClaims.Subject, "users/u-1"), new(Claims.ClientId, "imported-pairwise"),
        ], "test"));
        var error = await Assert.ThrowsAsync<OAuthException>(() => issuer.IssueAsync(principal,
            new Dictionary<string, string?> {
                [Properties.GrantType] = GrantTypes.AuthorizationCode,
                [Properties.Scope] = Scopes.OpenId,
            }, AuthorizationSignInResponseKind.Token));

        Assert.Equal(OAuthErrors.ServerError, error.Status);
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Advertise_And_Replace_A_Pairwise_Subject_Policy_When_Operational() {
        using var host = factory.WithEnvironment("Native")
            .WithServices(services => services.PostConfigure<SchemataAuthorizationOptions>(o => o.PairwiseSalt = "test-salt"));
        using var client = host.CreateClient();

        using var discovery = JsonDocument.Parse(await client.GetStringAsync("/.well-known/openid-configuration"));
        Assert.Contains(discovery.RootElement.GetProperty("subject_types_supported").EnumerateArray(),
            item => item.GetString() == SubjectTypes.Pairwise);

        var (id, rat, created) = await RegisterAsync(client, new() {
            ["redirect_uris"] = new[] { "https://original.example/cb" }, ["subject_type"] = SubjectTypes.Pairwise,
        });
        Assert.Equal(SubjectTypes.Pairwise, created.GetProperty("subject_type").GetString());

        var replacement = await ReplaceAsync(client, id, new() {
            ["client_id"] = id, ["redirect_uris"] = new[] { "https://replacement.example/cb" },
            ["subject_type"] = SubjectTypes.Pairwise,
        }, rat);
        Assert.Equal(HttpStatusCode.OK, replacement.Status);
        using var metadata = JsonDocument.Parse(replacement.Body);
        Assert.Equal(SubjectTypes.Pairwise, metadata.RootElement.GetProperty("subject_type").GetString());
        Assert.Equal("https://replacement.example/cb",
            Assert.Single(metadata.RootElement.GetProperty("redirect_uris").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task Accept_Only_Installed_Rich_Types_And_Clear_Them_On_Replace() {
        using var host = factory.WithEnvironment("Rar");
        using var client = host.CreateClient();
        var rejected = await PostRawAsync(client, new() {
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
            ["authorization_details_types"] = new[] { "unknown" },
        });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.Status);
        using var error = JsonDocument.Parse(rejected.Body);
        Assert.Equal(OAuthErrors.InvalidClientMetadata, error.RootElement.GetProperty("error").GetString());
        var (clientId, rat, created) = await RegisterAsync(client, new() {
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
            ["authorization_details_types"] = new[] { "payment_initiation" },
        });
        Assert.Equal("payment_initiation", created.GetProperty("authorization_details_types")[0].GetString());
        var replaced = await ReplaceAsync(client, clientId, new() {
            ["client_id"] = clientId, ["redirect_uris"] = new[] { "https://rp.example/cb" },
        }, rat);
        Assert.Equal(HttpStatusCode.OK, replaced.Status);
        using var cleared = JsonDocument.Parse(replaced.Body);
        Assert.False(cleared.RootElement.TryGetProperty("authorization_details_types", out _));
    }

    [Theory]
    [InlineData(ResponseTypes.Code, new[] { GrantTypes.AuthorizationCode })]
    [InlineData(ResponseTypes.Token, new[] { GrantTypes.Implicit })]
    [InlineData(ResponseTypes.IdToken, new[] { GrantTypes.Implicit })]
    [InlineData("id_token token", new[] { GrantTypes.Implicit })]
    [InlineData("code id_token", new[] { GrantTypes.AuthorizationCode, GrantTypes.Implicit })]
    [InlineData("code token", new[] { GrantTypes.AuthorizationCode, GrantTypes.Implicit })]
    [InlineData("code id_token token", new[] { GrantTypes.AuthorizationCode, GrantTypes.Implicit })]
    public async Task Register_Every_Supported_Response_Type_With_Its_Backing_Grants(string responseType, string[] grantTypes) {
        using var host = factory.WithEnvironment("Testing")
                                .WithServices(services => services.Configure<SchemataAuthorizationOptions>(PermitAllResponseTypes));
        using var client = host.CreateClient();

        var (_, _, created) = await RegisterAsync(client, new() {
            ["redirect_uris"]  = new[] { "https://rp.example/cb" },
            ["response_types"] = new[] { responseType },
            ["grant_types"]    = grantTypes,
        });

        Assert.Equal(responseType, created.GetProperty("response_types")[0].GetString());
        Assert.Equal(grantTypes, created.GetProperty("grant_types").EnumerateArray().Select(value => value.GetString()).ToArray());
    }

    [Fact]
    public async Task Reject_A_Response_Type_Without_Its_Backing_Grants() {
        using var host = factory.WithEnvironment("Testing")
                                .WithServices(services => services.Configure<SchemataAuthorizationOptions>(PermitAllResponseTypes));
        using var client = host.CreateClient();

        var (status, body) = await PostRawAsync(client, new() {
            ["redirect_uris"]  = new[] { "https://rp.example/cb" },
            ["response_types"] = new[] { "code id_token" },
            ["grant_types"]    = new[] { GrantTypes.AuthorizationCode },
        });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(OAuthErrors.InvalidClientMetadata,
            JsonDocument.Parse(body).RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Reject_A_Response_Type_The_Server_Does_Not_Advertise() {
        using var host   = factory.WithEnvironment("Testing");
        using var client = host.CreateClient();

        // The test server enables only the code flow; a hybrid is a legal OIDC registration
        // combination but the server never advertises or accepts it at the authorization endpoint.
        var (status, body) = await PostRawAsync(client, new() {
            ["redirect_uris"]  = new[] { "https://rp.example/cb" },
            ["response_types"] = new[] { "code id_token" },
            ["grant_types"]    = new[] { GrantTypes.AuthorizationCode, GrantTypes.Implicit },
        });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(OAuthErrors.InvalidClientMetadata,
            JsonDocument.Parse(body).RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Advertise_And_Register_An_Enabled_Hybrid_Response_Type() {
        using var host = factory.WithEnvironment("Testing").WithServices(services =>
            services.Configure<SchemataAuthorizationOptions>(options => {
                options.AllowedResponseTypes.Add("id_token token");
                options.AllowedResponseModes.Add(ResponseModes.Fragment);
            }));
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });

        using var response = await client.GetAsync("/.well-known/openid-configuration");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var advertised = document.RootElement.GetProperty("response_types_supported")
                                 .EnumerateArray().Select(value => value.GetString()).ToArray();
        Assert.Contains("id_token token", advertised);
        Assert.DoesNotContain("code id_token", advertised);

        var (clientId, _, created) = await RegisterAsync(client, new() {
            ["redirect_uris"]  = new[] { "https://rp.example/cb" },
            ["response_types"] = new[] { "id_token token" },
            ["grant_types"]    = new[] { GrantTypes.Implicit },
            ["scope"]          = "openid",
        });
        Assert.Equal("id_token token", created.GetProperty("response_types")[0].GetString());

        using var authorize = await client.GetAsync(
            $"/connect/authorize?client_id={clientId}"
          + "&redirect_uri=https%3A%2F%2Frp.example%2Fcb"
          + "&response_type=id_token%20token&scope=openid&state=xyz&nonce=n1"
          + "&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256");

        // The requested combination crosses the response-type gate the same way discovery
        // advertises it; the client has no authorize permission, so the next advisor answers.
        Assert.Equal(HttpStatusCode.Found, authorize.StatusCode);
        var location = authorize.Headers.Location!;
        var error    = HttpUtility.ParseQueryString(location.Query.TrimStart('?') + "&" + location.Fragment.TrimStart('#'));
        Assert.Equal(OAuthErrors.UnauthorizedClient, error["error"]);
        Assert.Equal("xyz", error["state"]);
    }

    [Fact]
    public async Task Advertise_And_Register_An_Enabled_Extension_Response_Type() {
        using var host = factory.WithEnvironment("Testing").WithServices(services =>
            services.Configure<SchemataAuthorizationOptions>(options => options.AllowedResponseTypes.Add("none")));
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });

        using var response = await client.GetAsync("/.well-known/openid-configuration");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var advertised = document.RootElement.GetProperty("response_types_supported")
                                 .EnumerateArray().Select(value => value.GetString()).ToArray();
        Assert.Contains("none", advertised);

        var (clientId, _, created) = await RegisterAsync(client, new() {
            ["redirect_uris"]  = new[] { "https://rp.example/cb" },
            ["response_types"] = new[] { "none" },
            ["grant_types"]    = new[] { GrantTypes.AuthorizationCode },
        });
        Assert.Equal("none", created.GetProperty("response_types")[0].GetString());

        using var authorize = await client.GetAsync(
            $"/connect/authorize?client_id={clientId}"
          + "&redirect_uri=https%3A%2F%2Frp.example%2Fcb"
          + "&response_type=none&scope=openid&state=xyz"
          + "&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256");

        Assert.Equal(HttpStatusCode.Found, authorize.StatusCode);
        var location = authorize.Headers.Location!;
        var error    = HttpUtility.ParseQueryString(location.Query.TrimStart('?') + "&" + location.Fragment.TrimStart('#'));
        Assert.Equal(OAuthErrors.UnauthorizedClient, error["error"]);
        Assert.Equal("xyz", error["state"]);
    }

    private static void PermitAllResponseTypes(SchemataAuthorizationOptions options) {
        foreach (var responseType in ResponseTypeGrantTypes.Requirements.Keys) {
            options.AllowedResponseTypes.Add(responseType);
        }
    }

    [Fact]
    public async Task Replace_Echoes_New_Metadata_And_Clears_Omitted_Values() {
        using var host   = factory.WithEnvironment("Testing");
        using var client = host.CreateClient();

        var (clientId, rat, created) = await RegisterAsync(client, new() {
            ["redirect_uris"]                         = new[] { "https://rp.example/cb" },
            ["client_name"]                           = "Before",
            ["require_pushed_authorization_requests"] = true,
        });

        Assert.True(created.GetProperty("require_pushed_authorization_requests").GetBoolean());

        var (status, body, _) = await ReplaceAsync(client, clientId, new() {
            ["client_id"]     = clientId,
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
            ["client_name"]   = "After",
        }, rat);

        Assert.Equal(HttpStatusCode.OK, status);
        var replaced = JsonDocument.Parse(body).RootElement;
        Assert.Equal("After", replaced.GetProperty("client_name").GetString());
        Assert.True(!replaced.TryGetProperty("require_pushed_authorization_requests", out var par)
                 || par.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task Roundtrip_And_Clear_Localized_And_Dpop_Metadata_Through_Persistence() {
        using var host = factory.WithEnvironment("Dpop");
        using var client = host.CreateClient();
        var (clientId, rat, created) = await RegisterAsync(client, new() {
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
            ["client_name#fr-CA"] = "Nom",
            ["logo_uri#fr-CA"] = "https://rp.example/fr.png",
            ["dpop_bound_access_tokens"] = true,
        });
        Assert.Equal("Nom", created.GetProperty("client_name#fr-CA").GetString());
        using var read = new HttpRequestMessage(HttpMethod.Get, $"/connect/register/{clientId}");
        read.Headers.Authorization = new("Bearer", rat);
        using var response = await client.SendAsync(read);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var stored = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Nom", stored.RootElement.GetProperty("client_name#fr-CA").GetString());
        Assert.Equal("https://rp.example/fr.png", stored.RootElement.GetProperty("logo_uri#fr-CA").GetString());
        Assert.True(stored.RootElement.GetProperty("dpop_bound_access_tokens").GetBoolean());
        Assert.Equal(created.GetProperty("client_id_issued_at").GetInt64(), stored.RootElement.GetProperty("client_id_issued_at").GetInt64());
        var replaced = await ReplaceAsync(client, clientId, new() {
            ["client_id"] = clientId, ["redirect_uris"] = new[] { "https://rp.example/cb" },
        }, stored.RootElement.GetProperty("registration_access_token").GetString());
        Assert.Equal(HttpStatusCode.OK, replaced.Status);
        using var cleared = JsonDocument.Parse(replaced.Body);
        Assert.False(cleared.RootElement.TryGetProperty("client_name#fr-CA", out _));
        Assert.False(cleared.RootElement.TryGetProperty("logo_uri#fr-CA", out _));
        Assert.False(cleared.RootElement.GetProperty("dpop_bound_access_tokens").GetBoolean());
    }

    [Fact]
    public async Task Replace_Requires_A_Registration_Access_Token_Bound_To_The_Client() {
        using var host   = factory.WithEnvironment("Testing");
        using var client = host.CreateClient();

        var (clientId, _, _) = await RegisterAsync(client, new() {
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
        });
        var (_, otherRat, _) = await RegisterAsync(client, new() {
            ["redirect_uris"] = new[] { "https://other.example/cb" },
        });

        var anonymous = await ReplaceAsync(client, clientId, new() {
            ["client_id"]     = clientId,
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
        }, null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.Status);
        Assert.Equal("Bearer error=\"invalid_token\"", anonymous.WwwAuthenticate);

        var foreign = await ReplaceAsync(client, clientId, new() {
            ["client_id"]     = clientId,
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
        }, otherRat);
        Assert.Equal(HttpStatusCode.Unauthorized, foreign.Status);
        Assert.Equal("Bearer error=\"invalid_token\"", foreign.WwwAuthenticate);
    }

    [Fact]
    public async Task Replace_Rejects_A_Client_Supplied_Registration_Uri() {
        using var host   = factory.WithEnvironment("Testing");
        using var client = host.CreateClient();

        var (clientId, rat, _) = await RegisterAsync(client, new() {
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
        });

        var (status, body, _) = await ReplaceAsync(client, clientId, new() {
            ["client_id"]               = clientId,
            ["redirect_uris"]           = new[] { "https://rp.example/cb" },
            ["registration_client_uri"] = "https://forged.example/register",
        }, rat);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(OAuthErrors.InvalidRequest, JsonDocument.Parse(body).RootElement.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("logo_uri", "https://rp.example/a b")]
    [InlineData("client_uri", "/home")]
    [InlineData("policy_uri", "not a URL")]
    [InlineData("tos_uri", "https://")]
    [InlineData("logo_uri#fr", "/logo.png")]
    [InlineData("client_uri#fr", "https://rp.example/accueil page")]
    [InlineData("policy_uri#fr", "not a URL")]
    [InlineData("tos_uri#fr", "https://")]
    public async Task Display_Url_Validation_Is_Shared_And_Failed_Replacement_Preserves_Previous_Metadata(
        string field, string malformed
    ) {
        using var host = factory.WithEnvironment("Testing").WithServices(services =>
            services.AddSingleton<IHttpClientFactory, UnexpectedMetadataHttpClient>());
        using var client = host.CreateClient();
        var body = new Dictionary<string, object?> {
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
            [field] = malformed,
        };
        var (createStatus, createError) = await PostRawAsync(client, body);
        Assert.Equal(HttpStatusCode.BadRequest, createStatus);
        using var createDocument = JsonDocument.Parse(createError);
        Assert.Equal(OAuthErrors.InvalidClientMetadata, createDocument.RootElement.GetProperty("error").GetString());

        const string valid = "http://rp.example/metadata";
        body[field] = valid;
        var (clientId, rat, _) = await RegisterAsync(client, body);

        body["client_id"] = clientId;
        body[field] = malformed;
        var (status, error, _) = await ReplaceAsync(client, clientId, body, rat);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        using var errorDocument = JsonDocument.Parse(error);
        Assert.Equal(OAuthErrors.InvalidClientMetadata, errorDocument.RootElement.GetProperty("error").GetString());

        using var read = new HttpRequestMessage(HttpMethod.Get, $"/connect/register/{clientId}");
        read.Headers.Authorization = new("Bearer", rat);
        using var response = await client.SendAsync(read);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var existing = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(valid, existing.RootElement.GetProperty(field).GetString());
    }

    [Fact]
    public async Task Registered_Client_Secret_Authenticates_Only_Against_Its_Security_Row_Binding() {
        using var host = factory.WithServices(services =>
            services.AddKeyedScoped<IPasswordHasher<SchemataSecurity>, RowBoundHasher>(SecurityConstants.Algorithms.Pbkdf2));
        using var client = host.CreateClient();
        var metadata = new Dictionary<string, object?> {
            ["grant_types"] = new[] { GrantTypes.ClientCredentials },
            ["token_endpoint_auth_method"] = ClientAuthMethods.ClientSecretPost,
            ["scope"] = "api",
        };
        var (first, _, registered) = await RegisterAsync(client, metadata);
        var (second, _, _) = await RegisterAsync(client, metadata);
        var secret = registered.GetProperty("client_secret").GetString()!;
        using (var scope = host.Services.CreateScope()) {
            var apps = scope.ServiceProvider.GetRequiredService<IApplicationManager<SchemataApplication>>();
            var firstApp = await apps.FindByClientIdAsync(first);
            var secondApp = await apps.FindByClientIdAsync(second);
            Assert.NotNull(firstApp);
            Assert.NotNull(secondApp);
            firstApp.Permissions = ["e:/Connect/Token"];
            secondApp.Permissions = ["e:/Connect/Token"];
            await apps.UpdateAsync(firstApp);
            await apps.UpdateAsync(secondApp);

            var store = scope.ServiceProvider.GetRequiredService<ISecurityStore<SchemataSecurity>>();
            var firstRow = Assert.Single(await store.ListByParentAsync(firstApp.CanonicalName, SecurityConstants.Kinds.Password).ToListAsync());
            var secondRow = Assert.Single(await store.ListByParentAsync(secondApp.CanonicalName, SecurityConstants.Kinds.Password).ToListAsync());
            secondRow.Value = firstRow.Value;
            await store.UpdateAsync(secondRow);
        }

        using var accepted = await ExchangeAsync(first);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        using var rejected = await ExchangeAsync(second);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var error = await rejected.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(OAuthErrors.InvalidClient, error.GetProperty("error").GetString());

        Task<HttpResponseMessage> ExchangeAsync(string clientId) =>
            client.PostAsync(Endpoints.Token, new FormUrlEncodedContent(new Dictionary<string, string> {
                ["grant_type"] = GrantTypes.ClientCredentials, ["scope"] = "api",
                ["client_id"] = clientId, ["client_secret"] = secret,
            }));
    }

    private sealed class UnexpectedMetadataHttpClient : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException(
            $"Display URL registration attempted to resolve HTTP client '{name}'.");
    }

    private sealed class RowBoundHasher : IPasswordHasher<SchemataSecurity>
    {
        private readonly PasswordHasher<SchemataSecurity> _inner = new();

        public string HashPassword(SchemataSecurity user, string password) =>
            _inner.HashPassword(user, $"{user.Parent}:{user.Key}:{password}");

        public PasswordVerificationResult VerifyHashedPassword(SchemataSecurity user, string hashedPassword, string providedPassword) =>
            _inner.VerifyHashedPassword(user, hashedPassword, $"{user.Parent}:{user.Key}:{providedPassword}");
    }

    [Fact]
    public async Task Registration_Maps_Malformed_Bodies_To_Protocol_Errors() {
        using var host   = factory.WithEnvironment("Testing");
        using var client = host.CreateClient();

        // Malformed JSON and wrongly-typed fields are OAuth errors, never uncaught 500s.
        using var malformed = new HttpRequestMessage(HttpMethod.Post, "/connect/register") {
            Content = new StringContent("{ not json", Encoding.UTF8, "application/json"),
        };
        malformed.Headers.Authorization = new("Bearer", "initial-token");
        using var malformedResponse = await client.SendAsync(malformed);
        Assert.Equal(HttpStatusCode.BadRequest, malformedResponse.StatusCode);
        var malformedBody = JsonDocument.Parse(await malformedResponse.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(OAuthErrors.InvalidClientMetadata, malformedBody.GetProperty("error").GetString());

        var (wrongTypeStatus, wrongTypeBody) = await PostRawAsync(client, new() {
            ["redirect_uris"] = "not-an-array",
        });
        Assert.Equal(HttpStatusCode.BadRequest, wrongTypeStatus);
        Assert.Equal(OAuthErrors.InvalidClientMetadata,
            JsonDocument.Parse(wrongTypeBody).RootElement.GetProperty("error").GetString());

        var (statementStatus, statementBody) = await PostRawAsync(client, new() {
            ["redirect_uris"]      = new[] { "https://rp.example/cb" },
            ["software_statement"] = 42,
        });
        Assert.Equal(HttpStatusCode.BadRequest, statementStatus);
        Assert.Equal(OAuthErrors.InvalidSoftwareStatement,
            JsonDocument.Parse(statementBody).RootElement.GetProperty("error").GetString());

        var (clientId, rat, _) = await RegisterAsync(client, new() {
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
        });
        var (putStatus, putBody, _) = await ReplaceAsync(client, clientId, new() {
            ["client_id"]     = clientId,
            ["redirect_uris"] = 42,
        }, rat);
        Assert.Equal(HttpStatusCode.BadRequest, putStatus);
        Assert.Equal(OAuthErrors.InvalidClientMetadata,
            JsonDocument.Parse(putBody).RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Trusted_Statements_Take_Priority_And_Echo_Exactly_On_Create_And_Replace() {
        using var host = factory.WithEnvironment("Testing")
                                .WithServices(services => services.AddSingleton<ISoftwareStatementValidator>(new TrustingValidator()));
        using var client = host.CreateClient();

        var (clientId, rat, created) = await RegisterAsync(client, new() {
            ["redirect_uris"]      = new[] { "https://rp.example/cb" },
            ["client_name"]        = "Body Name",
            ["software_statement"] = TrustingValidator.Statement,
        });

        // The statement claim wins over the body; the server-managed client_id claim is ignored;
        // the submitted statement string is stored and echoed verbatim.
        Assert.Equal("Trusted RP", created.GetProperty("client_name").GetString());
        Assert.False(string.IsNullOrWhiteSpace(clientId));
        Assert.NotEqual("forged-id", clientId);
        Assert.Equal(TrustingValidator.Statement, created.GetProperty("software_statement").GetString());

        var (status, body, _) = await ReplaceAsync(client, clientId, new() {
            ["client_id"]          = clientId,
            ["redirect_uris"]      = new[] { "https://rp.example/cb" },
            ["client_name"]        = "Replaced Body",
            ["software_statement"] = TrustingValidator.Statement,
        }, rat);

        Assert.Equal(HttpStatusCode.OK, status);
        var replaced = JsonDocument.Parse(body).RootElement;
        Assert.Equal("Trusted RP", replaced.GetProperty("client_name").GetString());
        Assert.Equal(clientId, replaced.GetProperty("client_id").GetString());
        Assert.Equal(TrustingValidator.Statement, replaced.GetProperty("software_statement").GetString());

        using var read = new HttpRequestMessage(HttpMethod.Get, $"/connect/register/{clientId}");
        read.Headers.Authorization = new("Bearer", rat);
        using var response = await client.SendAsync(read);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var persisted = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(clientId, persisted.GetProperty("client_id").GetString());
        Assert.Equal("Trusted RP", persisted.GetProperty("client_name").GetString());
        Assert.Equal(TrustingValidator.Statement, persisted.GetProperty("software_statement").GetString());
    }

    [Theory]
    [InlineData("/relative", "jwks_uri")]
    [InlineData("http://rp.example/jwks", "jwks_uri")]
    [InlineData("not a uri", "initiate_login_uri")]
    [InlineData("http://rp.example/login", "initiate_login_uri")]
    public async Task Invalid_Https_Create_Metadata_Writes_Nothing(string value, string field) {
        using var host = factory.WithEnvironment("Testing");
        using var client = host.CreateClient();
        var before = await CountRowsAsync(host);
        var body = new Dictionary<string, object?> {
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
            [field] = value,
        };

        var (status, payload) = await PostRawAsync(client, body);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(OAuthErrors.InvalidClientMetadata,
            JsonDocument.Parse(payload).RootElement.GetProperty("error").GetString());
        Assert.Equal(before, await CountRowsAsync(host));
    }

    [Theory]
    [InlineData("/relative", "jwks_uri")]
    [InlineData("http://rp.example/jwks", "jwks_uri")]
    [InlineData("not a uri", "initiate_login_uri")]
    [InlineData("http://rp.example/login", "initiate_login_uri")]
    public async Task Invalid_Https_Replace_Metadata_Preserves_The_Registration(string value, string field) {
        using var host = factory.WithEnvironment("Testing");
        using var client = host.CreateClient();
        var (clientId, rat, _) = await RegisterAsync(client, new() {
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
            ["client_name"] = "Before",
            ["jwks_uri"] = "https://rp.example/original-jwks",
        });
        var before = await ReadApplicationAsync(host, clientId);
        var beforeRows = await CountRowsAsync(host);

        var (status, payload, _) = await ReplaceAsync(client, clientId, new() {
            ["client_id"] = clientId,
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
            [field] = value,
        }, rat);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(OAuthErrors.InvalidClientMetadata,
            JsonDocument.Parse(payload).RootElement.GetProperty("error").GetString());
        Assert.Equal(before, await ReadApplicationAsync(host, clientId));
        Assert.Equal(beforeRows, await CountRowsAsync(host));
    }

    [Fact]
    public async Task Valid_Https_Key_And_Login_Uris_Survive_Create_And_Replace() {
        using var host = factory.WithEnvironment("Testing");
        using var client = host.CreateClient();
        var (clientId, rat, created) = await RegisterAsync(client, new() {
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
            ["jwks_uri"] = "https://rp.example/jwks",
            ["initiate_login_uri"] = "https://rp.example/login",
        });
        Assert.Equal("https://rp.example/jwks", created.GetProperty("jwks_uri").GetString());
        Assert.Equal("https://rp.example/login", created.GetProperty("initiate_login_uri").GetString());

        var (status, payload, _) = await ReplaceAsync(client, clientId, new() {
            ["client_id"] = clientId,
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
            ["jwks_uri"] = "https://rp.example/replaced-jwks",
            ["initiate_login_uri"] = "https://rp.example/replaced-login",
        }, rat);

        Assert.Equal(HttpStatusCode.OK, status);
        var replaced = JsonDocument.Parse(payload).RootElement;
        Assert.Equal("https://rp.example/replaced-jwks", replaced.GetProperty("jwks_uri").GetString());
        Assert.Equal("https://rp.example/replaced-login", replaced.GetProperty("initiate_login_uri").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ClientAuthMethods.ClientSecretPost)]
    public async Task Post_Registration_Rolls_Back_Atomically_When_Token_Creation_Fails(string? authMethod) {
        using var host = factory.WithEnvironment("Testing")
                                .WithServices(services => services.TryAddEnumerable(
                                    ServiceDescriptor.Singleton<IRepositoryAddAdvisor<SchemataToken>>(new VetoRegistrationTokenAdvisor())));
        using var client = host.CreateClient();
        var before = await CountRowsAsync(host);
        var request = new Dictionary<string, object?> {
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
            ["client_name"] = "Atomic-Rollback-RP",
        };
        if (authMethod is not null) {
            request["token_endpoint_auth_method"] = authMethod;
        }

        var (status, _) = await PostRawAsync(client, request);

        Assert.Equal(HttpStatusCode.PreconditionFailed, status);
        Assert.Equal(before, await CountRowsAsync(host));
    }

    [Fact]
    public async Task Put_Switching_From_None_To_Secret_Auth_Method_Issues_And_Returns_Client_Secret() {
        using var host = factory.WithEnvironment("Testing");
        using var client = host.CreateClient();

        var (clientId, rat, created) = await RegisterAsync(client, new() {
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
            ["token_endpoint_auth_method"] = ClientAuthMethods.None,
            ["grant_types"] = new[] { GrantTypes.AuthorizationCode, GrantTypes.ClientCredentials },
        });
        Assert.False(created.TryGetProperty("client_secret", out var initialSecret) && initialSecret.ValueKind == JsonValueKind.String);

        var (status, body, _) = await ReplaceAsync(client, clientId, new() {
            ["client_id"] = clientId,
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
            ["token_endpoint_auth_method"] = ClientAuthMethods.ClientSecretPost,
            ["grant_types"] = new[] { GrantTypes.AuthorizationCode, GrantTypes.ClientCredentials },
        }, rat);

        Assert.Equal(HttpStatusCode.OK, status);
        using var replaced = JsonDocument.Parse(body);
        var issuedSecret = replaced.RootElement.GetProperty("client_secret").GetString();
        Assert.False(string.IsNullOrWhiteSpace(issuedSecret));
        Assert.Equal(0, replaced.RootElement.GetProperty("client_secret_expires_at").GetInt64());

        using (var scope = host.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<Schemata.Authorization.Skeleton.Managers.IApplicationManager<Schemata.Authorization.Skeleton.Entities.SchemataApplication>>();
            var entity  = await manager.FindByClientIdAsync(clientId, CancellationToken.None);
            Assert.NotNull(entity);
            entity.Permissions = ["e:/Connect/Token"];
            await manager.UpdateAsync(entity, CancellationToken.None);
        }

        using var tokenResponse = await client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string> {
            ["grant_type"] = GrantTypes.ClientCredentials,
            ["client_id"] = clientId,
            ["client_secret"] = issuedSecret,
        }));
        Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("secret")]
    [InlineData("application")]
    public async Task Replace_With_None_Revokes_Every_Active_Secret_Or_Rolls_Back_The_Whole_Change(string? veto) {
        const string marker = "veto-client-secret";
        using var host = factory.WithEnvironment("Testing").WithServices(services => {
            if (veto == "secret") services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryUpdateAdvisor<SchemataSecurity>, VetoSecretRevocation>());
            if (veto == "application") services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryUpdateAdvisor<SchemataApplication>, VetoApplicationReplacement>());
        });
        using var client = host.CreateClient();
        var (clientId, rat, _) = await RegisterAsync(client, new() {
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
            ["token_endpoint_auth_method"] = ClientAuthMethods.ClientSecretPost,
        });
        using var scope = host.Services.CreateScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AuthorizationDbContext>>();
        string parent;
        await using (var db = await dbFactory.CreateDbContextAsync()) {
            parent = (await db.Applications.SingleAsync(app => app.ClientId == clientId)).CanonicalName!;
            db.Securities.AddRange(
                new() { Uid = Guid.NewGuid(), Parent = parent, Key = marker, Status = "valid", Kind = "secret", Usage = "authentication" },
                new() { Uid = Guid.NewGuid(), Parent = parent, Key = "signing", Status = "valid", Kind = "secret", Usage = "signing" },
                new() { Uid = Guid.NewGuid(), Parent = parent, Key = "encryption-set", Status = "valid", Kind = "jwks", Usage = "encryption" },
                new() { Uid = Guid.NewGuid(), Parent = parent, Key = "public", Status = "valid", Kind = "public-key", Usage = "authentication" });
            await db.SaveChangesAsync();
        }

        var replaced = await ReplaceAsync(client, clientId, new() {
            ["client_id"] = clientId,
            ["redirect_uris"] = new[] { "https://rp.example/cb" },
            ["token_endpoint_auth_method"] = ClientAuthMethods.None,
        }, rat);
        Assert.Equal(veto is null ? HttpStatusCode.OK : HttpStatusCode.Conflict, replaced.Status);

        await using var verify = await dbFactory.CreateDbContextAsync();
        var method = (await verify.Applications.SingleAsync(app => app.ClientId == clientId)).TokenEndpointAuthMethod;
        Assert.Equal(veto is not null ? ClientAuthMethods.ClientSecretPost : ClientAuthMethods.None, method);
        var rows = await verify.Securities.Where(row => row.Parent == parent).ToListAsync();
        var secrets = rows.Where(row => row.Usage == "authentication" && row.Kind is "password" or "secret").ToList();
        Assert.Equal(2, secrets.Count);
        Assert.All(secrets, row => Assert.Equal(veto is not null ? "valid" : "revoked", row.Status));
        Assert.Equal("valid", Assert.Single(rows, row => row.Key == "signing").Status);
        Assert.Equal("valid", Assert.Single(rows, row => row.Key == "public").Status);
        Assert.Equal("valid", Assert.Single(rows, row => row.Key == "encryption-set").Status);
    }

    private sealed class VetoApplicationReplacement : IRepositoryUpdateAdvisor<SchemataApplication>
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(
            AdviceContext context, IRepository<SchemataApplication> repository, SchemataApplication entity,
            MutationOptions options, CancellationToken ct
        ) {
            return Task.FromResult(entity.TokenEndpointAuthMethod == ClientAuthMethods.None
                ? AdviseResult.Block : AdviseResult.Continue);
        }
    }

    private sealed class VetoSecretRevocation : IRepositoryUpdateAdvisor<SchemataSecurity>
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(
            AdviceContext context, IRepository<SchemataSecurity> repository, SchemataSecurity entity,
            MutationOptions options, CancellationToken ct
        ) {
            return Task.FromResult(entity.Key == "veto-client-secret" && entity.Status == "revoked"
                ? AdviseResult.Block : AdviseResult.Continue);
        }
    }

    private sealed class VetoRegistrationTokenAdvisor : IRepositoryAddAdvisor<SchemataToken>
    {
        public int Order => AdviceAddCanonicalName.DefaultOrder + 10;

        public Task<AdviseResult> AdviseAsync(
            AdviceContext              context,
            IRepository<SchemataToken> repository,
            SchemataToken              entity,
            MutationOptions            options,
            CancellationToken          ct
        ) {
            return Task.FromResult(entity.Type == TokenTypes.Registration
                ? AdviseResult.Block
                : AdviseResult.Continue);
        }
    }

    private static async Task<(int Applications, int Securities, int Tokens)> CountRowsAsync(WebAppFactory host) {
        using var scope = host.Services.CreateScope();
        await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AuthorizationDbContext>>().CreateDbContextAsync();
        return (await context.Applications.CountAsync(), await context.Securities.CountAsync(), await context.Tokens.CountAsync());
    }

    private static async Task<string?> ReadApplicationAsync(WebAppFactory host, string clientId) {
        using var scope = host.Services.CreateScope();
        await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AuthorizationDbContext>>().CreateDbContextAsync();
        var application = await context.Applications.SingleAsync(app => app.ClientId == clientId);
        var keyUri = await context.Securities.Where(row => row.Parent == application.CanonicalName
                                                        && row.Kind == "jwks_uri" && row.Status == "valid")
                                  .Select(row => row.Value)
                                  .SingleOrDefaultAsync();
        return $"{application.ClientName}|{keyUri}|{application.InitiateLoginUri}";
    }

    private static async Task<(string ClientId, string Rat, JsonElement Created)> RegisterAsync(
        HttpClient                  client,
        Dictionary<string, object?> body
    ) {
        var (status, payload) = await PostRawAsync(client, body);
        Assert.True(HttpStatusCode.Created == status, $"{(int)status}: {payload}");
        var root = JsonDocument.Parse(payload).RootElement.Clone();
        return (root.GetProperty("client_id").GetString()!,
            root.GetProperty("registration_access_token").GetString()!, root);
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostRawAsync(HttpClient client, Dictionary<string, object?> body) {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/connect/register") {
            Content = JsonContent.Create(body),
        };
        request.Headers.Authorization = new("Bearer", "initial-token");
        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<(HttpStatusCode Status, string Body, string? WwwAuthenticate)> ReplaceAsync(
        HttpClient                  client,
        string                      clientId,
        Dictionary<string, object?> body,
        string?                     rat
    ) {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/connect/register/{clientId}") {
            Content = JsonContent.Create(body),
        };
        if (rat is not null) {
            request.Headers.Authorization = new("Bearer", rat);
        }

        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(),
            response.Headers.WwwAuthenticate.ToString() is { Length: > 0 } challenge ? challenge : null);
    }

    private sealed class TrustingValidator : ISoftwareStatementValidator
    {
        public const string Statement = "eyJhbGciOiJSUzI1NiJ9.eyJpc3MiOiJzb2Z0d2FyZSJ9.c2ln";

        public Task<SoftwareStatementValidationResult> ValidateAndExtractAsync(string softwareStatement, CancellationToken ct = default) {
            IDictionary<string, JsonElement>? claims = softwareStatement == Statement
                ? new Dictionary<string, JsonElement> {
                    ["client_name"] = JsonSerializer.Deserialize<JsonElement>("\"Trusted RP\""),
                    ["client_id"]   = JsonSerializer.Deserialize<JsonElement>("\"forged-id\""),
                }
                : null;
            return Task.FromResult(claims is null ? SoftwareStatementValidationResult.Unapproved : SoftwareStatementValidationResult.Approved(claims));
        }
    }
}
