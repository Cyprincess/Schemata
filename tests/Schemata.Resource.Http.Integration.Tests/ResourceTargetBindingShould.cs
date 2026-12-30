#nullable enable

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Resource.Http.Integration.Tests.Fixtures;
using Schemata.Tests.ResourceTransport;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ResourceTargetBindingShould
{
    private const string Record = ParentedRecordActions.Record;
    private const string Sibling = ParentedRecordActions.Sibling;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shared_Message_Verbs_Authorize_And_Mutate_Their_Own_Targets(bool reverse) {
        using var baseline = new WebAppFactory();
        using var host = SecureHost(baseline, reverse);
        using var http = host.CreateClient();
        await SeedAsync(host);

        Authenticate(http);
        using var instance = await http.PostAsJsonAsync($"/v1/{Record}:mark", new { name = Sibling });
        Assert.Equal(HttpStatusCode.OK, instance.StatusCode);
        using var collection = await http.PostAsJsonAsync("/v1/parents/sibling/records:markAll?parent=parents/allowed",
            new { parent = "parents/allowed", name = Record });
        Assert.Equal(HttpStatusCode.OK, collection.StatusCode);
        using var denied = await http.PostAsJsonAsync("/v1/parents/allowed/records:markAll", new { parent = "parents/sibling" });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var missing = await http.PostAsJsonAsync("/v1/parents/allowed/records:mark", new { name = Record });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        await using var db = await OpenDbAsync(host);
        Assert.Equal("initial:instance", (await db.ParentedRecords.SingleAsync(row => row.CanonicalName == Record)).Note);
        Assert.Equal("initial:collection", (await db.ParentedRecords.SingleAsync(row => row.CanonicalName == Sibling)).Note);
    }

    [Fact]
    public async Task Http_List_Uses_Only_The_Parent_In_The_Route() {
        using var host = new WebAppFactory();
        using var http = host.CreateClient();
        await SeedAsync(host);

        string[] queries = ["", "?parent=", "?parent=parents%2Fallowed", "?parent=parents%2Fsibling"];
        foreach (var query in queries) {
            using var response = await http.GetAsync($"/v1/parents/allowed/records{query}");
            response.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var row = Assert.Single(body.RootElement.GetProperty("records").EnumerateArray());
            Assert.Equal(Record, row.GetProperty("name").GetString());
        }
    }

    [Fact]
    public async Task Http_List_Cursor_Cannot_Be_Used_On_A_Sibling_Route() {
        using var host = new WebAppFactory();
        using var http = host.CreateClient();
        await SeedAsync(host);
        await using (var db = await OpenDbAsync(host)) {
            db.ParentedRecords.Add(new() { Uid = Guid.NewGuid(), Name = "three", CanonicalName = "parents/allowed/records/three", ParentId = "allowed" });
            await db.SaveChangesAsync();
        }

        using var first = await http.GetAsync("/v1/parents/allowed/records?page_size=1");
        first.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var token = Assert.IsType<string>(body.RootElement.GetProperty("next_page_token").GetString());

        using var sibling = await http.GetAsync($"/v1/parents/sibling/records?parent=parents%2Fallowed&page_token={Uri.EscapeDataString(token)}");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, sibling.StatusCode);
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("hidden")]
    public async Task Update_Replay_Uses_Current_Row_Policy_Without_Repeating_The_Mutation(string revocation) {
        using var baseline = new WebAppFactory();
        using var host = SecureHost(baseline);
        using var http = host.CreateClient();
        await SeedAsync(host);
        var body = new { request_id = Guid.NewGuid().ToString(), note = "changed" };

        Authenticate(http);
        using var first = await http.PatchAsJsonAsync($"/v1/{Record}", body);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        await SetNoteAsync(host, "intervening");
        using var replay = await http.PatchAsJsonAsync($"/v1/{Record}", body);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal("changed", (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("note").GetString());
        Assert.Equal("intervening", await ReadNoteAsync(host));
        await SetNoteAsync(host, revocation);
        using var denied = await http.PatchAsJsonAsync($"/v1/{Record}", body);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        Assert.Equal(revocation, await ReadNoteAsync(host));
    }

    [Fact]
    public async Task Method_Replay_Is_Issuer_Bound_And_Stops_Disclosing_After_Row_Revocation() {
        using var baseline = new WebAppFactory();
        using var host = SecureHost(baseline);
        using var http = host.CreateClient();
        await SeedAsync(host);
        var id = Guid.NewGuid().ToString();

        Authenticate(http);
        Assert.Equal("initial:instance", await InvokeHttpAsync("https://issuer-one.example"));
        Assert.Equal("initial:instance", await InvokeHttpAsync("https://issuer-one.example"));
        Assert.Equal("initial:instance:instance", await InvokeHttpAsync("https://issuer-two.example"));
        await SetNoteAsync(host, "revoked");
        using var denied = await InvokeHttpRequestAsync("https://issuer-one.example");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("revoked", await ReadNoteAsync(host));

        async Task<HttpResponseMessage> InvokeHttpRequestAsync(string issuer) {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/{Record}:mark") {
                Content = JsonContent.Create(new { request_id = id }),
            };
            request.Headers.Add("X-Test-Issuer", issuer);
            return await http.SendAsync(request);
        }

        async Task<string?> InvokeHttpAsync(string issuer) {
            using var response = await InvokeHttpRequestAsync(issuer);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("note").GetString();
        }
    }

    [Fact]
    public async Task Create_Replay_Requires_Access_To_The_Committed_Row() {
        using var baseline = new WebAppFactory();
        using var host = SecureHost(baseline);
        using var http = host.CreateClient();
        Authenticate(http);
        var body = new { request_id = Guid.NewGuid().ToString(), note = "first" };

        using var first = await http.PostAsJsonAsync("/v1/parents/allowed/records", body);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        using var authorized = await http.PostAsJsonAsync("/v1/parents/allowed/records", body);
        Assert.Equal(HttpStatusCode.Created, authorized.StatusCode);
        var firstName = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString();
        Assert.Equal(firstName, (await authorized.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString());

        await using var db = await OpenDbAsync(host);
        var row = Assert.Single(await db.ParentedRecords.ToListAsync());
        row.Note = "revoked";
        await db.SaveChangesAsync();

        using var denied = await http.PostAsJsonAsync("/v1/parents/allowed/records", body);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("revoked", Assert.Single(await db.ParentedRecords.AsNoTracking().ToListAsync()).Note);
    }

    private static WebApplicationFactory<Program> SecureHost(WebAppFactory baseline, bool reverse = false) =>
        baseline.WithWebHostBuilder(builder => builder.UseSetting("ParentActions", reverse ? "reverse" : "forward"));

    private static void Authenticate(HttpClient http) {
        http.DefaultRequestHeaders.Add("X-Test-Auth", "valid");
        http.DefaultRequestHeaders.Add("X-Test-Subject", "same-subject");
    }

    private static Task<TestDbContext> OpenDbAsync(WebApplicationFactory<Program> host) =>
        host.Services.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync();

    private static async Task SeedAsync(WebApplicationFactory<Program> host) {
        await using var db = await OpenDbAsync(host);
        await ParentedRecordActions.SeedAsync(db);
    }

    private static async Task SetNoteAsync(WebApplicationFactory<Program> host, string note) {
        await using var db = await OpenDbAsync(host);
        var row = await db.ParentedRecords.SingleAsync(row => row.CanonicalName == Record);
        row.Note = note;
        await db.SaveChangesAsync();
    }

    private static async Task<string?> ReadNoteAsync(WebApplicationFactory<Program> host) {
        await using var db = await OpenDbAsync(host);
        return await db.ParentedRecords.Where(row => row.CanonicalName == Record).Select(row => row.Note).SingleAsync();
    }
}
