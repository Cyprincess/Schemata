using System;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Push.Grpc.Integration.Tests.Fixtures;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;
using Xunit;
using static Schemata.Push.Grpc.Integration.Tests.Fixtures.PushGrpcAuthenticationHandler;

namespace Schemata.Push.Grpc.Integration.Tests;

public sealed class PushControlGrpcShould
{
    private sealed class Factory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) {
            builder.UseEnvironment("Testing");
            builder.UseContentRoot(AppContext.BaseDirectory);
            builder.ConfigureServices(services => {
                services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataPushSubscription>, BlockCreate>());
                services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryUpdateAdvisor<SchemataPushSubscription>, VetoRestore>());
            });
        }
    }

    [Fact]
    public async Task Derive_Owner_On_The_Server_And_Never_Return_Credentials() {
        using var factory = new Factory();
        using var alice = Client(factory, "users/alice", "push.subscriptions.create", "push.subscriptions.get", "push.subscriptions.delete");

        var created = await alice.CreateAsync(new CreatePushSubscriptionCommand {
            Provider = "fcm", ProviderKey = "device-secret", Metadata = { ["topic"] = "news" },
        });

        Assert.NotEqual(string.Empty, created.Uid);
        Assert.NotEqual(string.Empty, created.CanonicalName);
        Assert.Equal("fcm", created.Provider);
        Assert.NotNull(created.CreateTime);

        var listed = await alice.ListAsync(new() { Provider = "fcm" });
        var row = Assert.Single(listed.Subscriptions);
        Assert.Equal(created.Uid, row.Uid);
        Assert.Equal("fcm", row.Provider);

        using var bob = Client(factory, "users/bob", "push.subscriptions.get");
        var bobList = await bob.ListAsync(new());
        Assert.Empty(bobList.Subscriptions);

        await Assert.ThrowsAsync<RpcException>(() => bob.DeleteAsync(new() { Provider = "fcm", ProviderKey = "device-secret" }));

        _ = await alice.DeleteAsync(new() { Provider = "fcm", ProviderKey = "device-secret" });
        var afterDelete = await alice.ListAsync(new());
        Assert.Empty(afterDelete.Subscriptions);
    }

    [Fact]
    public async Task Return_An_Empty_View_When_Subscription_Create_Is_Not_Applied() {
        using var factory = new Factory();
        using var client = Client(factory, "users/alice", "push.subscriptions.create");

        var created = await client.CreateAsync(new() { Provider = "blocked", ProviderKey = "device-secret" });

        Assert.Equal(string.Empty, created.Uid);
        Assert.Equal(string.Empty, created.CanonicalName);
        Assert.Equal(string.Empty, created.Provider);
        Assert.Null(created.CreateTime);
        Assert.Null(created.UpdateTime);
    }

    [Theory]
    [InlineData("blocked", false)]
    [InlineData("handled", false)]
    [InlineData("restore-blocked", true)]
    [InlineData("restore-handled", true)]
    public async Task Both_Transports_Keep_Create_And_Restore_No_Write_Outcomes(string provider, bool restore) {
        using var factory = new Factory();
        using var rpc = Client(factory, "users/alice", "push.subscriptions.create", "push.subscriptions.delete");
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Owner", "users/alice");
        http.DefaultRequestHeaders.Add("X-Permissions", "push.subscriptions.create");
        const string key = "no-write-key";

        string? uid = null;
        DateTime? deleteTime = null;
        if (restore) {
            var created = await rpc.CreateAsync(new() { Provider = provider, ProviderKey = key, Metadata = { ["state"] = "original" } });
            Assert.NotEmpty(created.Uid);
            uid = created.Uid;
            await rpc.DeleteAsync(new() { Provider = provider, ProviderKey = key });
            var retained = Assert.Single(await ReadRows());
            deleteTime = retained.DeleteTime;
            Assert.NotNull(deleteTime);
        }

        using var rejected = await http.PostAsJsonAsync(PushConstants.Routes.SubscriptionsPath,
            new { provider, provider_key = key, metadata = new { state = "replacement" } });
        Assert.Equal(HttpStatusCode.NoContent, rejected.StatusCode);
        Assert.Equal(string.Empty, await rejected.Content.ReadAsStringAsync());

        var rpcView = await rpc.CreateAsync(new() { Provider = provider, ProviderKey = key, Metadata = { ["state"] = "replacement" } });
        Assert.Equal(string.Empty, rpcView.Uid);
        Assert.Equal(string.Empty, rpcView.CanonicalName);
        Assert.Equal(string.Empty, rpcView.Provider);
        Assert.Null(rpcView.CreateTime);

        var rows = await ReadRows();
        if (restore) {
            var row = Assert.Single(rows);
            Assert.Equal(Guid.Parse(uid!), row.Uid);
            Assert.Equal(deleteTime, row.DeleteTime);
            Assert.Equal("original", row.Metadata?["state"]);
        } else {
            Assert.Empty(rows);
        }

        async Task<SchemataPushSubscription[]> ReadRows() {
            using var scope = factory.Services.CreateScope();
            await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PushGrpcDbContext>>().CreateDbContextAsync();
            return await db.Subscriptions.AsNoTracking().ToArrayAsync();
        }
    }

    [Fact]
    public async Task Report_Each_Transport_Outcome_Separately_On_Send() {
        using var factory = new Factory();
        using var operation = Client(factory, "users/operator", "push.send");

        var result = await operation.SendAsync(new() {
            MessageJson = "{\"title\":\"hi\"}",
            TargetKind = PushTargetKind.Broadcast,
        });

        Assert.Equal(2, result.Outcomes.Count);
        var ok = Assert.Single(result.Outcomes, o => o.Transport == "ok");
        Assert.Equal(TransportStatus.Sent, ok.Status);
        Assert.Equal("masked", ok.Address);
        var later = Assert.Single(result.Outcomes, o => o.Transport == "later");
        Assert.Equal(TransportStatus.Failed, later.Status);
        Assert.Equal("backend unavailable", later.Error);
    }

    [Fact]
    public async Task Reject_Send_Without_A_Message() {
        using var factory = new Factory();
        using var operation = Client(factory, "users/operator", "push.send");

        var error = await Assert.ThrowsAsync<RpcException>(() => operation.SendAsync(new() { TargetKind = PushTargetKind.Broadcast }));
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }

    [Fact]
    public async Task Deny_Unauthenticated_And_Unauthorized_Calls_When_Opted_In() {
        using var factory = new Factory();
        using var anonymous = Client(factory, null);
        var challenge = await Assert.ThrowsAsync<RpcException>(() => anonymous.SendAsync(new() {
            MessageJson = "{\"title\":\"hi\"}",
            TargetKind = PushTargetKind.Broadcast,
        }));
        Assert.Equal(StatusCode.Unauthenticated, challenge.StatusCode);

        using var reader = Client(factory, "users/reader", "push.subscriptions.get");
        var error = await Assert.ThrowsAsync<RpcException>(() => reader.CreateAsync(new() { Provider = "fcm", ProviderKey = "device-secret" }));
        Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
    }

    [Fact]
    public async Task Unprotected_Host_Does_Not_Enforce_Authentication_Or_Authorization() {
        using var factory = new Factory().WithWebHostBuilder(builder => builder.UseEnvironment("Unprotected"));
        using var anonymous = Client(factory, null);
        var result = await anonymous.SendAsync(new() {
            MessageJson = "{\"title\":\"hi\"}",
            TargetKind = PushTargetKind.Broadcast,
        });
        Assert.Equal(2, result.Outcomes.Count);
    }

    [Fact]
    public async Task Named_Scheme_Authentication_Gates_Grpc_Control_Calls() {
        using var factory = new Factory().WithWebHostBuilder(builder => builder.UseEnvironment("NamedScheme"));
        using var anonymous = Client(factory, null);
        var challenge = await Assert.ThrowsAsync<RpcException>(() => anonymous.SendAsync(new() {
            MessageJson = "{\"title\":\"hi\"}",
            TargetKind = PushTargetKind.Broadcast,
        }));
        Assert.Equal(StatusCode.Unauthenticated, challenge.StatusCode);

        using var authorized = Client(factory, "users/operator", "push.send");
        var result = await authorized.SendAsync(new() {
            MessageJson = "{\"title\":\"hi\"}",
            TargetKind = PushTargetKind.Broadcast,
        });
        Assert.Equal(2, result.Outcomes.Count);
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
            return Task.FromResult(entity.Provider switch {
                "blocked" => AdviseResult.Block,
                "handled" => AdviseResult.Handle,
                _ => AdviseResult.Continue,
            });
        }
    }

    private sealed class VetoRestore : IRepositoryUpdateAdvisor<SchemataPushSubscription>
    {
        public int Order => int.MaxValue;

        public Task<AdviseResult> AdviseAsync(
            AdviceContext context, IRepository<SchemataPushSubscription> repository,
            SchemataPushSubscription entity, MutationOptions options, CancellationToken ct
        ) => Task.FromResult(entity.DeleteTime is not null ? AdviseResult.Continue : entity.Provider switch {
            "restore-blocked" => AdviseResult.Block,
            "restore-handled" => AdviseResult.Handle,
            _ => AdviseResult.Continue,
        });
    }

    private static PushRpc Client(WebApplicationFactory<Program> factory, string? owner, params string[] permissions) {
        var http = factory.CreateClient(new() { BaseAddress = new("http://localhost") });
        if (owner is not null) http.DefaultRequestHeaders.Add("X-Owner", owner);
        if (permissions.Length > 0) http.DefaultRequestHeaders.Add("X-Permissions", string.Join(",", permissions));
        var model = factory.Services.GetRequiredService<PushGrpcModel>();
        return new(GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http }), model);
    }
}
