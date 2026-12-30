using System.Threading.Tasks;

using Moq;
using Schemata.Authorization.Foundation.Managers;
using Schemata.Authorization.Skeleton.Entities;

using Schemata.Entity.Repository;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

public class SchemataApplicationManagerShould
{
    private static SchemataApplicationManager<SchemataApplication, SchemataAuthorization> CreateManager() {
        return new(new Mock<System.IServiceProvider>().Object,
            new Mock<IResourceMutation<SchemataApplication>>().Object);
    }

    private static SchemataApplication AppWith(params string[] uris) {
        return new() { ClientId = "client-1", RedirectUris = [.. uris] };
    }

    [Theory]
    [InlineData("code id_token", "id_token code",  true)]
    [InlineData("code id_token", "code  id_token", true)]
    [InlineData("code  id_token", "id_token code", true)]
    [InlineData("code id_token", "code id_token",  true)]
    [InlineData("code id_token", "code",           false)]
    [InlineData("code id_token", "id_token token", false)]
    [InlineData("code id_token", "",               false)]
    [InlineData("code id_token", "   ",            false)]
    public async Task Admit_Equivalent_Response_Types_And_Reject_Unregistered_Ones(
        string registered, string query, bool expected) {
        var app           = AppWith("https://rp.example/cb");
        app.ResponseTypes = [registered, ResponseTypes.Token];
        Assert.Equal(expected, await CreateManager().HasResponseTypeAsync(app, query));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Reject_Missing_Response_Type_Or_Application(string? query) {
        var app           = AppWith("https://rp.example/cb");
        app.ResponseTypes = [ResponseTypes.Code];
        var manager = CreateManager();
        Assert.False(await manager.HasResponseTypeAsync(app, query));
        Assert.False(await manager.HasResponseTypeAsync(null, ResponseTypes.Code));
    }

    [Theory]
    // The RFC 8252 §7.3 exemption: only the port may differ on http loopback IP literals.
    [InlineData("http://127.0.0.1:4200/cb",          "http://127.0.0.1:9999/cb",          true)]
    [InlineData("http://127.0.0.1:4200/cb",          "http://127.0.0.1:4200/cb",          true)]
    [InlineData("http://[::1]:4200/cb",              "http://[::1]:1/cb",                 true)]
    [InlineData("http://127.0.0.1/cb",               "http://127.0.0.1:8080/cb",          true)]
    [InlineData("http://127.0.0.1:1/cb?a=1&b=2",     "http://127.0.0.1:2/cb?a=1&b=2",     true)]
    // Every other raw difference fails, including spellings Uri would normalize away.
    [InlineData("http://127.0.0.1:4200/cb",          "http://127.0.0.1:9999/other",       false)]
    [InlineData("http://127.0.0.1:1/cb?a=1",         "http://127.0.0.1:2/cb?a=2",         false)]
    [InlineData("http://127.0.0.1:1/cb?a=1&b=2",     "http://127.0.0.1:2/cb?b=2&a=1",     false)]
    [InlineData("HTTP://127.0.0.1:1/cb",             "http://127.0.0.1:2/cb",             false)]
    [InlineData("https://127.0.0.1:1/cb",            "https://127.0.0.1:2/cb",            false)]
    [InlineData("http://127.1:1/cb",                 "http://127.0.0.1:2/cb",             false)]
    [InlineData("http://127.1:1/cb",                 "http://127.1:2/cb",                 false)]
    [InlineData("http://127.0.0.1:1/cb",             "http://[::1]:1/cb",                 false)]
    [InlineData("http://127.0.0.1:1/cb/a%7eb",       "http://127.0.0.1:2/cb/a~b",         false)]
    [InlineData("http://127.0.0.1:1/a/../cb",        "http://127.0.0.1:2/cb",             false)]
    [InlineData("http://user@127.0.0.1:1/cb",        "http://127.0.0.1:2/cb",             false)]
    // localhost is outside the §7.3 exemption: it matches only through exact text.
    [InlineData("http://localhost:4200/cb",          "http://localhost:9999/cb",          false)]
    [InlineData("http://localhost:4200/cb",          "http://localhost:4200/cb",          true)]
    // Non-loopback profiles require exact ordinal text; no case, port, or query leniency.
    [InlineData("https://rp.example/cb",             "https://rp.example/cb",             true)]
    [InlineData("https://rp.example/cb",             "https://rp.example/cb?x=1",         false)]
    [InlineData("https://rp.example:443/cb",         "https://rp.example/cb",             false)]
    [InlineData("https://RP.example/cb",             "https://rp.example/cb",             false)]
    [InlineData("com.example.app:/cb",               "com.example.app:/cb",               true)]
    [InlineData("com.example.app:/cb",               "com.example.app:/cb?x=1",           false)]
    [InlineData("com.example.app:/cb",               "com.example.app:/other",            false)]
    public async Task Match_Loopback_Ip_Literals_With_Any_Port_Only(
        string registered, string requested, bool expected) {
        var manager = CreateManager();
        var app     = AppWith(registered);

        var result = await manager.ValidateRedirectUriAsync(app, requested);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("http://user@127.0.0.1:4200/cb")]
    [InlineData("http://127.0.0.1:4200/cb#frag")]
    [InlineData("https://user@rp.example/cb")]
    [InlineData("https://rp.example/cb#frag")]
    [InlineData("com.example.app://user@host/cb")]
    [InlineData("com.example.app:/cb#frag")]
    public async Task Reject_Userinfo_And_Fragments_Even_When_Registered_And_Requested_Are_Identical(string uri) {
        var manager = CreateManager();
        var app     = AppWith(uri);

        Assert.False(await manager.ValidateRedirectUriAsync(app, uri));
    }


}