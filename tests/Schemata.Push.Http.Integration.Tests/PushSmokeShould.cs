using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Schemata.Push.Skeleton.Entities;
using Schemata.Entity.Repository;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Schemata.Push.Http.Integration.Tests;

public sealed class PushSmokeShould
{
    private sealed class SmokeFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) {
            builder.UseEnvironment("Testing");
            builder.UseContentRoot(Path.GetDirectoryName(typeof(Program).Assembly.Location)!);
        }
    }

    [Fact]
    public async Task List_And_Delete_The_Persisted_Owner_Subscription_Without_Exposing_Its_Key() {
        using var factory = new SmokeFactory();
        using var alice = Client(factory, "users/alice", "push.subscriptions.create", "push.subscriptions.get", "push.subscriptions.delete");
        using var created = await alice.PostAsync("/v1/push/subscriptions", Json("""{"provider":"fcm","provider_key":"smoke-device-token"}"""));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createdBody = await created.Content.ReadAsStringAsync();
        Assert.DoesNotContain("smoke-device-token", createdBody);
        using var createdJson = JsonDocument.Parse(createdBody);
        var id = createdJson.RootElement.GetProperty("uid").GetGuid();

        using var listed = await alice.GetAsync("/v1/push/subscriptions");
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var listBody = await listed.Content.ReadAsStringAsync();
        Assert.DoesNotContain("smoke-device-token", listBody);
        using var listJson = JsonDocument.Parse(listBody);
        var entry = Assert.Single(listJson.RootElement.GetProperty("subscriptions").EnumerateArray());
        Assert.Equal(id, entry.GetProperty("uid").GetGuid());
        Assert.Equal("fcm", entry.GetProperty("provider").GetString());

        using (var scope = factory.Services.CreateScope()) {
            var row = await scope.ServiceProvider.GetRequiredService<IRepository<SchemataPushSubscription>>()
                .SingleOrDefaultAsync(query => query);
            Assert.NotNull(row);
            Assert.Equal(id, row.Uid);
            Assert.Equal("users/alice", row.Owner);
            Assert.Equal("smoke-device-token", row.ProviderKey);
        }

        using var deletion = new HttpRequestMessage(HttpMethod.Delete, "/v1/push/subscriptions") {
            Content = Json("""{"provider":"fcm","provider_key":"smoke-device-token"}"""),
        };
        using var deleted = await alice.SendAsync(deletion);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var verification = factory.Services.CreateScope();
        Assert.Equal(0, await verification.ServiceProvider.GetRequiredService<IRepository<SchemataPushSubscription>>()
            .CountAsync(query => query));
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory, string owner, params string[] permissions) {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Owner", owner);
        if (permissions.Length > 0) client.DefaultRequestHeaders.Add("X-Permissions", string.Join(",", permissions));
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
}
