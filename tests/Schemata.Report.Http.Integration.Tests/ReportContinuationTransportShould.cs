using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Schemata.Report.Testing;
using Xunit;
using static Schemata.Report.Testing.ReportTenantContinuationScenario;

namespace Schemata.Report.Http.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Integration")]
public sealed class ReportContinuationTransportShould
{
    [Fact]
    public async Task Page_Real_SQLite_Rows_Over_HTTP_And_Reject_Cross_Target() {
        await using var fixture = new SnapshotRelationFixture();
        await fixture.CreateAsync();
        using var client = fixture.CreateClient();
        var values = new List<int>();
        string? token = null;
        string? firstToken = null;
        do {
            var suffix = token is null ? "" : "&page_token=" + Uri.EscapeDataString(token);
            using var response = await client.GetAsync("/v1/reports/A/snapshots/daily:read?page_size=1" + suffix);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var page = await response.Content.ReadFromJsonAsync<JsonElement>();
            values.AddRange(page.GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("value").GetInt32()));
            token = page.TryGetProperty("next_page_token", out var next) ? next.GetString() : null;
            firstToken ??= token;
        } while (token is not null);
        Assert.Equal(new[] { 1, 2, 3 }, values);
        Assert.NotNull(firstToken);
        using var wrongTarget = await client.GetAsync("/v1/reports/B/snapshots/daily:read?page_size=1&page_token=" + Uri.EscapeDataString(firstToken));
        Assert.Equal(HttpStatusCode.BadRequest, wrongTarget.StatusCode);
        var body = await wrongTarget.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("INVALID_ARGUMENT", body.GetProperty("error").GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("subject")]
    [InlineData("tenant")]
    public async Task Reject_Changed_Server_Caller_Context_Over_HTTP(string changed) {
        await using var fixture = Create();
        await fixture.CreateAsync();
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Add(SubjectHeader, "alice");
        client.DefaultRequestHeaders.Add(TenantHeader, FirstTenant);
        using var first = await client.GetAsync("/v1/reports/A/snapshots/daily:read?page_size=1");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var page = await first.Content.ReadFromJsonAsync<JsonElement>();
        var token = page.GetProperty("next_page_token").GetString()!;
        using (var resumed = await client.GetAsync("/v1/reports/A/snapshots/daily:read?page_size=1&page_token=" + Uri.EscapeDataString(token))) {
            Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
            var continued = await resumed.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(2, Assert.Single(continued.GetProperty("rows").EnumerateArray()).GetProperty("value").GetInt32());
        }
        client.DefaultRequestHeaders.Remove(SubjectHeader);
        client.DefaultRequestHeaders.Add(SubjectHeader, changed == "subject" ? "bob" : "alice");
        client.DefaultRequestHeaders.Remove(TenantHeader);
        client.DefaultRequestHeaders.Add(TenantHeader, changed == "tenant" ? SecondTenant : FirstTenant);
        using var rejected = await client.GetAsync("/v1/reports/A/snapshots/daily:read?page_size=1&page_token=" + Uri.EscapeDataString(token));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    }
}
