using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Push.Http.Integration.Tests.Fixtures;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Xunit;

namespace Schemata.Push.Http.Integration.Tests;

public sealed class PushControlShould
{
    private sealed class Factory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) {
            builder.UseEnvironment("Testing");
            builder.UseContentRoot(Path.GetDirectoryName(typeof(Program).Assembly.Location)!);
            builder.ConfigureServices(services => services.TryAddEnumerable(
                ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataPushSubscription>, BlockCreate>()));
        }
    }

    [Fact]
    public async Task Derive_Owner_On_The_Server_And_Never_Return_Credentials() {
        using var factory = new Factory();
        var alice = Client(factory, "users/alice", "push.subscriptions.create", "push.subscriptions.get", "push.subscriptions.delete");
        var create = await alice.PostAsync("/v1/push/subscriptions", Json("""{"provider":"fcm","provider_key":"device-secret","metadata":{"topic":"news"}}"""));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await create.Content.ReadAsStringAsync();
        Assert.Contains("fcm", created);
        Assert.DoesNotContain("device-secret", created);
        Assert.DoesNotContain("topic", created);

        var listed = await alice.GetAsync("/v1/push/subscriptions?provider=fcm");
        listed.EnsureSuccessStatusCode();
        var listBody = await listed.Content.ReadAsStringAsync();
        Assert.Contains("fcm", listBody);
        Assert.DoesNotContain("device-secret", listBody);

        var bob = Client(factory, "users/bob", "push.subscriptions.get");
        var bobList = await bob.GetAsync("/v1/push/subscriptions");
        bobList.EnsureSuccessStatusCode();
        Assert.DoesNotContain("fcm", await bobList.Content.ReadAsStringAsync());

        var bobDelete = await bob.SendAsync(new(HttpMethod.Delete, "/v1/push/subscriptions") {
            Content = Json("""{"provider":"fcm","provider_key":"device-secret"}"""),
        });
        Assert.Equal(HttpStatusCode.Forbidden, bobDelete.StatusCode);
        var aliceList = await alice.GetAsync("/v1/push/subscriptions");
        Assert.Contains("fcm", await aliceList.Content.ReadAsStringAsync());

        var deleted = await alice.SendAsync(new(HttpMethod.Delete, "/v1/push/subscriptions") {
            Content = Json("""{"provider":"fcm","provider_key":"device-secret"}"""),
        });
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        var afterDelete = await alice.GetAsync("/v1/push/subscriptions");
        Assert.DoesNotContain("fcm", await afterDelete.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Return_NoContent_When_Subscription_Create_Is_Not_Applied() {
        using var factory = new Factory();
        var client = Client(factory, "users/alice", "push.subscriptions.create");

        var response = await client.PostAsync("/v1/push/subscriptions",
            Json("""{"provider":"blocked","provider_key":"device-secret"}"""));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Authentication_And_Operation_Policies_Gate_Control_Calls() {
        using var factory = new Factory();
        using var anonymous = factory.CreateClient();
        using var challenge = await anonymous.PostAsync("/v1/push/subscriptions:send",
            Json("""{"message":{"title":"hi"},"target":{"kind":"broadcast"},"metadata":{}}"""));
        Assert.Equal(HttpStatusCode.Unauthorized, challenge.StatusCode);

        using var deniedClient = Client(factory, "users/reader", "push.subscriptions.get");
        using var denied = await deniedClient.PostAsync("/v1/push/subscriptions",
            Json("""{"provider":"fcm","provider_key":"device-secret"}"""));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task Unprotected_Host_Does_Not_Enforce_Authentication_Or_Authorization() {
        using var factory = new Factory().WithWebHostBuilder(builder => builder.UseEnvironment("Unprotected"));
        using var anonymous = factory.CreateClient();
        using var response = await anonymous.PostAsync("/v1/push/subscriptions:send",
            Json("""{"message":{"title":"hi"},"target":{"kind":"broadcast"},"metadata":{}}"""));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Named_Scheme_Authentication_Gates_Http_Control_Calls() {
        using var factory = new Factory().WithWebHostBuilder(builder => builder.UseEnvironment("NamedScheme"));
        using var anonymous = factory.CreateClient();
        using var challenge = await anonymous.PostAsync("/v1/push/subscriptions:send",
            Json("""{"message":{"title":"hi"},"target":{"kind":"broadcast"},"metadata":{}}"""));
        Assert.Equal(HttpStatusCode.Unauthorized, challenge.StatusCode);

        using var authorized = Client(factory, "users/operator", "push.send");
        using var sent = await authorized.PostAsync("/v1/push/subscriptions:send",
            Json("""{"message":{"title":"hi"},"target":{"kind":"broadcast"},"metadata":{}}"""));
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
    }

    [Fact]
    public async Task Denial_Error_Reports_Exact_Push_Policy_Permission_Under_UseSecurity() {
        using var factory = new Factory();
        using var deniedClient = Client(factory, "users/reader");
        using var denied = await deniedClient.PostAsync("/v1/push/subscriptions",
            Json("""{"provider":"fcm","provider_key":"device-secret"}"""));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var body = await denied.Content.ReadAsStringAsync();
        Assert.Contains("push.subscriptions.create", body, System.StringComparison.Ordinal);
        Assert.DoesNotContain("schemata-push-subscription", body, System.StringComparison.Ordinal);
    }

    [Fact]
    public async Task Custom_Access_Provider_Allows_Without_Permission_Claim() {
        using var factory = new Factory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddScoped<Schemata.Security.Skeleton.IAccessProvider<SchemataPushSubscription, Schemata.Push.Skeleton.Control.CreatePushControlRequest>>(
                _ => new AllowCreatePushAccessProvider())));
        using var noClaims = Client(factory, "users/alice");
        using var created = await noClaims.PostAsync("/v1/push/subscriptions",
            Json("""{"provider":"fcm","provider_key":"device-secret"}"""));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
    }

    private sealed class AllowCreatePushAccessProvider
        : Schemata.Security.Skeleton.IAccessProvider<SchemataPushSubscription, Schemata.Push.Skeleton.Control.CreatePushControlRequest>
    {
        public Task<Schemata.Security.Skeleton.AccessDecision> HasAccessAsync(
            SchemataPushSubscription? entity,
            Schemata.Security.Skeleton.AccessContext<Schemata.Push.Skeleton.Control.CreatePushControlRequest> context,
            System.Security.Claims.ClaimsPrincipal? principal,
            CancellationToken ct = default
        ) => Task.FromResult(Schemata.Security.Skeleton.AccessDecision.Allowed);
    }

    [Fact]
    public async Task Send_Delivers_The_Payload_And_Reports_Each_Transport_Outcome() {
        using var factory = new Factory();
        using var operatorClient = Client(factory, "users/operator", "push.send");
        using var response = await operatorClient.PostAsync("/v1/push/subscriptions:send",
            Json("""{"message":{"title":"notice"},"target":{"kind":"broadcast"},"metadata":{}}"""));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var results = body.RootElement.GetProperty("results").EnumerateArray()
            .ToDictionary(result => result.GetProperty("transport").GetString()!);
        Assert.Equal(2, results.Count);
        Assert.Equal("sent", results["ok"].GetProperty("status").GetString());
        Assert.Equal("failed", results["later"].GetProperty("status").GetString());
        Assert.Equal("backend unavailable", results["later"].GetProperty("error").GetString());

        var receiver = factory.Services.GetServices<IPushTransport>().OfType<RecordingTransport>().Single(transport => transport.Name == "ok");
        var input = Assert.Single(receiver.Deliveries);
        Assert.Equal("notice", Assert.IsType<JsonElement>(input.Message).GetProperty("title").GetString());
        Assert.IsType<BroadcastTarget>(input.Target);
        Assert.Equal(PushPriority.Normal, input.Options.Priority);
    }

    private sealed class BlockCreate : IRepositoryAddAdvisor<SchemataPushSubscription>
    {
        public int Order => int.MaxValue;

        public Task<AdviseResult> AdviseAsync(
            AdviceContext                         context,
            IRepository<SchemataPushSubscription> repository,
            SchemataPushSubscription              entity,
            MutationOptions                       options,
            CancellationToken                     ct
        ) {
            return Task.FromResult(entity.Provider == "blocked" ? AdviseResult.Block : AdviseResult.Continue);
        }
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory, string owner, params string[] permissions) {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Owner", owner);
        if (permissions.Length > 0) client.DefaultRequestHeaders.Add("X-Permissions", string.Join(",", permissions));
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
}
