using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Scim;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Tests.AuthorizationScim;

internal sealed class AuthorizationScimHost<TEntryPoint>(string environment = "Testing", Action<IServiceCollection>? configure = null)
    : WebApplicationFactory<TEntryPoint>
    where TEntryPoint : class
{
    protected override void ConfigureWebHost(IWebHostBuilder builder) {
        builder.UseEnvironment(environment);
        builder.UseSetting(AuthorizationScimTestHost.HostSetting, "true");
        builder.UseContentRoot(AppContext.BaseDirectory);
        if (configure is not null) {
            builder.ConfigureServices(configure);
        }
    }
}

internal static class ScimRequests
{
    internal const string Applications = "/scim/v2/Applications";
    internal const string ApplicationSchema = "https://github.com/Cyprincess/Schemata/scim/schemas/2.0/Application";
    internal const string AuthorizationSchema = "https://github.com/Cyprincess/Schemata/scim/schemas/2.0/ApplicationAuthorization";

    internal static Dictionary<string, object?> ValidBody(string name, string externalId) {
        return new() {
            ["schemas"] = new[] { ApplicationSchema },
            ["tokenEndpointAuthMethod"] = ClientAuthMethods.None,
            ["redirectUris"] = new[] { "https://localhost/callback" },
            ["grantTypes"] = new[] { GrantTypes.AuthorizationCode, GrantTypes.RefreshToken },
            ["responseTypes"] = new[] { ResponseTypes.Code },
            ["clientName"] = name,
            ["externalId"] = externalId,
            ["scope"] = "openid offline_access",
        };
    }

    internal static HttpClient Client<TEntryPoint>(AuthorizationScimHost<TEntryPoint> host, string domain = "domain-a")
        where TEntryPoint : class {
        var client = host.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-Scim", "1");
        client.DefaultRequestHeaders.Add("X-Test-Domain", domain);
        return client;
    }

    internal static async Task<Response> SendAsync(
        HttpClient client,
        HttpMethod method,
        string uri,
        object? body = null,
        bool privileged = false
    ) {
        using var request = new HttpRequestMessage(method, uri);
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, ScimConstants.MediaType);
        if (privileged) request.Headers.Add("X-Test-Permissions", "allow");
        using var response = await client.SendAsync(request);
        return new(response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    internal static async Task<Response> RegisterAsync(HttpClient client, Dictionary<string, object?> body) {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/connect/register") {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new("Bearer", "initial-token");
        using var response = await client.SendAsync(request);
        return new(response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    internal static async Task<Response> RequestRegistrationAsync(
        HttpClient client, HttpMethod method, string clientId, string token, object? body = null
    ) {
        using var request = new HttpRequestMessage(method, $"/connect/register/{clientId}");
        request.Headers.Authorization = new("Bearer", token);
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request);
        return new(response.StatusCode, await response.Content.ReadAsStringAsync()) {
            Challenges = response.Headers.WwwAuthenticate.ToArray(),
        };
    }

    internal static async Task<JsonElement> JsonAsync(HttpResponseMessage response) {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    internal sealed record Response(HttpStatusCode Status, string Body)
    {
        public AuthenticationHeaderValue[] Challenges { get; init; } = [];

        public JsonElement Json() {
            using var document = JsonDocument.Parse(Body);
            return document.RootElement.Clone();
        }
    }
}
