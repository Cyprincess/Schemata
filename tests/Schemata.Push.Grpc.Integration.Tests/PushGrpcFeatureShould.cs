using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Push.Grpc.Integration.Tests.Fixtures;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Xunit;

namespace Schemata.Push.Grpc.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class PushGrpcFeatureShould
{
    [Fact]
    public Task UseGrpc_Maps_Endpoints_And_Preserves_Expired_Status() =>
        DeliverThroughGrpcAsync<SchemataPushSubscription>(custom: false, "pushSubscriptions");

    [Fact]
    public Task UseGrpc_Preserves_The_Selected_Subscription_Identity_Over_The_Wire() =>
        DeliverThroughGrpcAsync<CustomSubscription>(custom: true, "grpcSubscriptions");

    private static async Task DeliverThroughGrpcAsync<TSubscription>(bool custom, string collection)
        where TSubscription : SchemataPushSubscription, new() {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions {
            EnvironmentName = "Testing",
            ContentRootPath = AppContext.BaseDirectory,
        });
        ListenOptions? grpcListener = null;
        builder.WebHost.ConfigureKestrel(options => {
            options.Listen(IPAddress.Loopback, 0, listen => {
                listen.Protocols = HttpProtocols.Http2;
                grpcListener     = listen;
            });
        });

        var connectionString = $"Data Source=push-grpc-feature-{Guid.NewGuid():n};Mode=Memory;Cache=Shared";
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();

        builder.Services.AddAuthentication("Test")
               .AddScheme<AuthenticationSchemeOptions, PushGrpcAuthenticationHandler>("Test", _ => { });
        builder.Services.AddAuthorization(options => {
            foreach (var policy in new[] {
                PushPolicies.Create, PushPolicies.List, PushPolicies.Delete, PushPolicies.Send,
            }) {
                options.AddPolicy(policy, p => p.RequireAuthenticatedUser().RequireClaim("permission", policy));
            }
        });
        builder.Services.AddDbContextFactory<FeatureDb<TSubscription>>(options =>
            options.UseSqlite(connectionString).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        builder.Services.AddRepository<TSubscription, EfCoreRepository<FeatureDb<TSubscription>, TSubscription>>();
        var resourceRegistry = new ResourceRegistry();
        resourceRegistry.Add(new(typeof(TSubscription)), []);
        resourceRegistry.Add(new(typeof(TestSubject)), []);
        builder.Services.TryAddSingleton(resourceRegistry);
        builder.Services.TryAddSingleton<IResourceTypeResolver, DefaultResourceTypeResolver>();
        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Scoped<IRepositoryAddAdvisor<TSubscription>, NameSubscription<TSubscription>>());
        builder.Services.AddKeyedSingleton<IPushTransport>("ok", new RecordingTransport("ok"));
        builder.Services.AddKeyedSingleton<IPushTransport>("expired", new RecordingTransport("expired"));
        WireBindings.Register(builder.Services, "ok", "expired");
        builder.Services.AddSingleton<IPushAudiencePolicy, AllowTestBroadcast>();
        builder.Services.AddKeyedSingleton<IPushControlPolicy>("ok", new StandardSendControlPolicy());
        builder.Services.AddKeyedSingleton<IPushControlPolicy>("expired", new StandardSendControlPolicy());

        builder.UseSchemata(schema => {
            schema.UseAuthentication((AuthenticationBuilder _) => { });
            if (custom) schema.UsePush<TSubscription>().UseGrpc();
            else schema.UsePush().UseGrpc();
        });

        await using var app = builder.Build();
        using (var scope = app.Services.CreateScope()) {
            await scope.ServiceProvider.GetRequiredService<FeatureDb<TSubscription>>().Database.EnsureCreatedAsync();
            await WireBindings.EnrollAsync(scope.ServiceProvider, ["ok", "expired"]);
        }

        await app.StartAsync();
        try {
            var grpcAddress = new Uri($"http://{grpcListener!.IPEndPoint}");
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            http.DefaultRequestHeaders.Add("X-Owner", WireBindings.Owner);
            http.DefaultRequestHeaders.Add("X-Permissions", $"{PushPolicies.Send},{PushPolicies.List}");
            using var channel = GrpcChannel.ForAddress(grpcAddress, new() { HttpClient = http });
            var model = app.Services.GetRequiredService<PushGrpcModel>();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var options = new CallOptions(cancellationToken: deadline.Token);
            var invoker = channel.CreateCallInvoker();
            using var list = invoker.AsyncUnaryCall(model.List, null, options, new ListPushSubscriptionsQuery());
            var subscriptions = (await list.ResponseAsync).Subscriptions.OrderBy(row => row.Provider);
            Assert.Equal(new[] { ("expired", $"{collection}/feature-expired"), ("ok", $"{collection}/feature-ok") },
                subscriptions.Select(row => (row.Provider, row.CanonicalName)));
            using var call = invoker.AsyncUnaryCall(model.Send, null, options, new SendPushCommand {
                Id        = "feat-1",
                Mode      = PushWireMode.Immediate,
                Content   = new() { Contract = PushConstants.Content.Json, MediaType = PushConstants.MediaTypes.Json, Bytes = "{\"title\":\"hi\"}"u8.ToArray() },
                Target    = new() { Kind = PushTargetKind.Broadcast },
            });
            var result = await call.ResponseAsync;

            var ok = Assert.Single(result.Report!.Outcomes, o => o.Endpoint!.Provider == "ok");
            Assert.Equal(TransportStatus.Accepted, ok.Status);
            Assert.Equal($"{collection}/feature-ok", ok.Endpoint!.Reference);
            var expired = Assert.Single(result.Report!.Outcomes, o => o.Endpoint!.Provider == "expired");
            Assert.Equal(TransportStatus.Expired, expired.Status);
            Assert.Equal("subscription_expired", expired.Reason);
            Assert.Equal($"{collection}/feature-expired", expired.Endpoint!.Reference);

            using var rejected = invoker.AsyncUnaryCall(model.Send, null, options, new SendPushCommand {
                Id = "feat-invalid",
            });
            var error = await Assert.ThrowsAsync<RpcException>(() => rejected.ResponseAsync);
            Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
            Assert.Contains(error.Trailers, trailer => trailer.Key == "grpc-status-details-bin");
        } finally {
            await app.StopAsync();
        }
    }

    [CanonicalName("grpcSubscriptions/{grpc_subscription}")]
    private sealed class CustomSubscription : SchemataPushSubscription
    {
        public CustomSubscription() { }
    }

    private sealed class FeatureDb<TSubscription>(DbContextOptions<FeatureDb<TSubscription>> options) : DbContext(options)
        where TSubscription : SchemataPushSubscription
    {
        public DbSet<TSubscription> Subscriptions => Set<TSubscription>();
    }

    private sealed class NameSubscription<TSubscription> : IRepositoryAddAdvisor<TSubscription>
        where TSubscription : SchemataPushSubscription
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<TSubscription> repository,
            TSubscription entity, MutationOptions options, CancellationToken ct = default) {
            entity.Name = $"feature-{entity.Provider}";
            return Task.FromResult(AdviseResult.Continue);
        }
    }
}
