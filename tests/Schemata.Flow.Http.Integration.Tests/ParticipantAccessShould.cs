using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.Repository;
using Schemata.Flow.Foundation;
using Schemata.Tests.FlowTransport;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;

namespace Schemata.Flow.Http.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class ParticipantAccessShould(ParticipantWebAppFactory fixture) : IClassFixture<ParticipantWebAppFactory>
{
    [Fact]
    public async Task Filtering_Before_Pagination_And_Require_Eligibility_To_Complete() {
        var subject = "users/participant";
        var admin = Principal("users/admin", "start", "administer");
        SchemataProcess allowed;
        SchemataProcess hidden;
        string token;
        using (var scope = fixture.Services.CreateScope()) {
            var services = scope.ServiceProvider;
            await services.GetRequiredService<IProcessRegistry>().RegisterAsync<ReplacementFlow>(configure: c => c.Name = "participants");
            var runner = services.GetRequiredService<FlowRunner>();
            hidden = await runner.StartAsync("participants", null, admin, default);
            allowed = await runner.StartAsync("participants", null, admin, default);
            token = (await services.GetRequiredService<IRepository<SchemataProcessToken>>().FirstOrDefaultAsync(q => q.Where(t => t.Process == allowed.CanonicalName)))!.CanonicalName!;
            await services.GetRequiredService<FlowParticipantManager>().GrantAsync(allowed.CanonicalName!, subject, ProcessParticipationKind.Participation, admin);
        }
        using var client = Client(subject);
        var page = await client.GetAsync("/v1/processes?page_size=1");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        using var json = JsonDocument.Parse(await page.Content.ReadAsStringAsync());
        var process = Assert.Single(json.RootElement.GetProperty("processes").EnumerateArray());
        Assert.Equal(allowed.CanonicalName, process.GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/v1/" + allowed.CanonicalName)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/v1/" + hidden.CanonicalName)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await fixture.CreateClient().GetAsync("/v1/students")).StatusCode);
        client.DefaultRequestHeaders.Add("X-Permissions", "schemata-process.complete");
        var deniedMutation = await client.PostAsJsonAsync("/v1/" + allowed.CanonicalName + ":complete", new Skeleton.Models.CompleteActivityRequest { Token = token });
        Assert.Equal(HttpStatusCode.Forbidden, deniedMutation.StatusCode);
    }

    [Fact]
    public async Task Reject_Expired_And_Revoked_Participation() {
        var admin = Principal("users/manager", "start", "administer");
        SchemataProcess process;
        using (var scope = fixture.Services.CreateScope()) {
            var services = scope.ServiceProvider;
            await services.GetRequiredService<IProcessRegistry>().RegisterAsync<OriginalFlow>(configure: c => c.Name = "invalid-participants");
            process = await services.GetRequiredService<FlowRunner>().StartAsync("invalid-participants", null, admin, default);
            var manager = services.GetRequiredService<FlowParticipantManager>();
            await manager.GrantAsync(process.CanonicalName!, "users/expired", ProcessParticipationKind.Participation, admin, expiresAt: DateTimeOffset.UtcNow.AddDays(-1));
            var revoked = await manager.GrantAsync(process.CanonicalName!, "users/revoked", ProcessParticipationKind.Participation, admin);
            await manager.RevokeAsync(revoked.Uid, admin);
        }
        foreach (var subject in new[] { "users/expired", "users/revoked" }) {
            using var client = Client(subject);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/v1/" + process.CanonicalName)).StatusCode);
        }
    }

    private HttpClient Client(string subject) {
        var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Add("X-Subject", subject);
        return client;
    }

    private static ClaimsPrincipal Principal(string subject, params string[] operations) => new(new ClaimsIdentity(
        new[] { new Claim("sub", subject) }.Concat(operations.Select(op => new Claim("permission", "schemata-process." + op))), ParticipantAuthentication.SchemeName));
}
