using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Report.Foundation;
using Schemata.Report.Skeleton.Entities;
using Schemata.Scheduling.Skeleton;
using Schemata.Security.Foundation;
using Schemata.Security.Skeleton;
using Xunit;

namespace Schemata.Report.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public class ReportHttpIntegrationShould
{
    private const string ReportScheme = "test";
    private const string HostScheme = "report-host-default";

    [Fact]
    public async Task Generate_Requires_The_Named_Report_Scheme_And_Generate_Permission() {
        await using var host = await ReportHttpHost.StartAsync((schema, reports) => {
            schema.UseAuthentication(
                build: auth => auth.AddScheme<AuthenticationSchemeOptions, ReportAuthenticationHandler>(ReportScheme, _ => { })
                                   .AddScheme<AuthenticationSchemeOptions, ReportAuthenticationHandler>(HostScheme, _ => { }),
                authenticate: options => options.DefaultScheme = HostScheme,
                authorize: null);
            schema.Services.AddOptions<SchemataSecurityOptions>();
            schema.Services.AddScoped<IPermissionResolver, DefaultPermissionResolver>();
            schema.Services.AddScoped<IPermissionMatcher, DefaultPermissionMatcher>();

            SchemataReportBuilder<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk> configured =
                reports.WithAuthentication(ReportScheme).WithAuthorization();
            Assert.Same(reports, configured);
        });
        using var client = host.App.GetTestClient();
        const string request = """{ "name": "dsl-records", "sync": true }""";

        client.DefaultRequestHeaders.Authorization = new(HostScheme, "generate");
        using var wrongScheme = await GenerateAsync(client, request);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongScheme.StatusCode);

        client.DefaultRequestHeaders.Authorization = new(ReportScheme, "run");
        using var wrongPermission = await GenerateAsync(client, request);
        Assert.Equal(HttpStatusCode.Forbidden, wrongPermission.StatusCode);

        client.DefaultRequestHeaders.Authorization = new(ReportScheme, "generate");
        using var allowed = await GenerateAsync(client, request);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        var operation = await Json(allowed);
        Assert.True(operation.GetProperty("done").GetBoolean());
        var rows = operation.GetProperty("response").GetProperty("output").GetProperty("response").GetProperty("rows");
        Assert.Equal([1, 2, 3], rows.EnumerateArray().Select(row => row.GetProperty("value").GetInt32()).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectHiddenPublicField_BeforeInlineOrSnapshotGeneration(bool persist) {
        await using var host = await ReportHttpHost.StartAsync();
        using var client = host.App.GetTestClient();
        var definition = JsonSerializer.Serialize(new {
            sources = new[] { new { alias = "record", name = "source-records" } },
            selections = new[] { new { field = "record.secret" } },
        });
        using var created = await client.PostAsJsonAsync("/v1/reports", new { hostDefinition = definition, source_kind = 0 });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var name = (await Json(created)).GetProperty("name").GetString()!.Split('/').Last();
        using var generated = await GenerateAsync(client, JsonSerializer.Serialize(new { name, persist, sync = true }));
        var result = await Json(generated);
        Assert.Equal(HttpStatusCode.OK, generated.StatusCode);
        Assert.True(result.GetProperty("done").GetBoolean());
        Assert.Contains("public query model", result.GetProperty("error").GetProperty("message").GetString());
        Assert.False(result.TryGetProperty("response", out _));
        using var snapshots = await client.GetAsync($"/v1/reports/{name}/snapshots");
        Assert.Equal(HttpStatusCode.OK, snapshots.StatusCode);
        Assert.Empty((await Json(snapshots)).GetProperty("snapshots").EnumerateArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_Generate_Sync_And_Read_Persisted_Expression_Report(bool mountGrpc) {
        await using var host = await (mountGrpc
            ? ReportHttpHost.StartAsync((_, reports) => reports.MapGrpc())
            : ReportHttpHost.StartAsync());
        using var client = host.App.GetTestClient();
        var report = await CreateReportAsync(client);

        using var generated = await GenerateAsync(client, $$"""{ "name": "{{report}}", "persist": true, "sync": true }""");
        Assert.Equal(HttpStatusCode.OK, generated.StatusCode);
        var operation = await Json(generated);
        Assert.True(operation.GetProperty("done").GetBoolean());
        var operationName = operation.GetProperty("name").GetString();
        Assert.NotNull(operationName);

        using var found = await client.GetAsync("/v1/" + operationName);
        Assert.Equal(HttpStatusCode.OK, found.StatusCode);
        var foundJson = await Json(found);
        Assert.True(foundJson.GetProperty("done").GetBoolean());

        using var snapshots = await client.GetAsync($"/v1/reports/{report}/snapshots");
        Assert.Equal(HttpStatusCode.OK, snapshots.StatusCode);
        var snapshot = Assert.Single((await Json(snapshots)).GetProperty("snapshots").EnumerateArray());
        Assert.Equal(operationName, snapshot.GetProperty("operation").GetString());
        var snapshotName = snapshot.GetProperty("name").GetString();
        Assert.NotNull(snapshotName);

        using var get = await client.GetAsync("/v1/" + snapshotName);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Equal(operationName, (await Json(get)).GetProperty("operation").GetString());

        var rows = await ReadValuesAsync(client, snapshotName, 2);
        Assert.Equal([1, 2, 3], rows);

        using var createSnapshot = await client.PostAsJsonAsync($"/v1/reports/{report}/snapshots", new { });
        using var updateSnapshot = await client.PatchAsJsonAsync($"/v1/{snapshotName}", new { });
        using var deleteSnapshot = await client.DeleteAsync($"/v1/{snapshotName}");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, createSnapshot.StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, updateSnapshot.StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, deleteSnapshot.StatusCode);
        await using var scope = host.App.Services.CreateAsyncScope();
        var chunks = scope.ServiceProvider.GetRequiredService<IRepository<SchemataReportSnapshotChunk>>();
        var storedChunk = await chunks.FirstOrDefaultAsync(query => query.Where(row =>
            row.Index == 0 && row.CanonicalName!.StartsWith(snapshotName + "/chunks/")));
        Assert.NotNull(storedChunk);
        using var chunk = await client.GetAsync($"/v1/{storedChunk.CanonicalName}");
        Assert.Equal(HttpStatusCode.NotFound, chunk.StatusCode);
        Assert.Equal([1, 2, 3], await ReadValuesAsync(client, snapshotName, 2));
    }

    [Fact]
    public async Task Generate_Async_Exposes_Pending_Operation_And_Persists_Snapshot() {
        await using var host = await ReportHttpHost.StartAsync();
        using var client = host.App.GetTestClient();
        var report = await CreateReportAsync(client);

        using var response = await GenerateAsync(client, $$"""{ "name": "{{report}}", "persist": true }""");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var pending = await Json(response);
        Assert.False(pending.GetProperty("done").GetBoolean());
        var operationName = pending.GetProperty("name").GetString();
        Assert.NotNull(operationName);

        using var scope = host.App.Services.CreateScope();
        var operations = scope.ServiceProvider.GetRequiredService<IOperationService>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await operations.WaitAsync(operationName, timeout.Token);

        using var complete = await client.GetAsync("/v1/" + operationName, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, complete.StatusCode);
        var completed = await Json(complete);
        Assert.True(completed.GetProperty("done").GetBoolean());
        Assert.False(completed.TryGetProperty("error", out _));

        var snapshots = await client.GetFromJsonAsync<JsonElement>($"/v1/reports/{report}/snapshots", timeout.Token);
        var snapshot = Assert.Single(snapshots.GetProperty("snapshots").EnumerateArray());
        Assert.Equal(operationName, snapshot.GetProperty("operation").GetString());
    }

    [Fact]
    public async Task Reject_Ephemeral_Generate_Request_With_Both_Name_And_Query() {
        await using var host = await ReportHttpHost.StartAsync();
        using var client = host.App.GetTestClient();
        using var response = await GenerateAsync(client, """
            { "name": "dsl-records", "query": { "sources": [{ "alias": "record", "name": "source-records" }] }, "persist": false }
            """);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static async Task<string> CreateReportAsync(HttpClient client) {
        var definition = JsonSerializer.Serialize(new {
            sources = new[] { new { alias = "record", name = "source-records" } },
            selections = new[] { new { field = "value" } },
        }, SchemataJson.Default);
        using var response = await client.PostAsJsonAsync("/v1/reports", new {
            hostDefinition = definition,
            source_kind = 0,
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var created = await Json(response);
        Assert.Equal(definition, created.GetProperty("hostDefinition").GetString());
        Assert.False(created.TryGetProperty("definition", out _));
        var name = created.GetProperty("name").GetString();
        Assert.NotNull(name);
        return name.Split('/').Last();
    }

    private static Task<HttpResponseMessage> GenerateAsync(HttpClient client, string body) {
        return client.PostAsync("/v1/reports:generate", new StringContent(body, Encoding.UTF8, "application/json"));
    }

    private static async Task<List<int>> ReadValuesAsync(HttpClient client, string snapshotName, int pageSize) {
        var values = new List<int>();
        string? token = null;
        do {
            var suffix = token is null ? string.Empty : "&page_token=" + Uri.EscapeDataString(token);
            using var response = await client.GetAsync($"/v1/{snapshotName}:read?page_size={pageSize}{suffix}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var page = await Json(response);
            values.AddRange(page.GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("value").GetInt32()));
            token = page.TryGetProperty("next_page_token", out var next) ? next.GetString() : null;
        } while (token is not null);

        return values;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) {
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private sealed class ReportAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder
    ) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
            if (!AuthenticationHeaderValue.TryParse(Request.Headers.Authorization.ToString(), out var credentials)
                || credentials.Scheme != Scheme.Name) {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var principal = new ClaimsPrincipal(new ClaimsIdentity(
                [new("role", $"schemata-report.{credentials.Parameter}")], Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new(principal, Scheme.Name)));
        }
    }
}
