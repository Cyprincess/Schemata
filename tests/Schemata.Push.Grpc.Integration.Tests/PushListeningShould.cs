using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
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
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository.Advisors;
using Schemata.Push.Grpc.Integration.Tests.Fixtures;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Xunit;

namespace Schemata.Push.Grpc.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class PushListeningShould
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Both_Listeners_Preserve_Delivery_After_Repeated_And_Reordered_Installation(bool schemata, bool transportFirst) {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing", ContentRootPath = AppContext.BaseDirectory });
        ListenOptions? httpListener = null, grpcListener = null;
        builder.WebHost.ConfigureKestrel(options => {
            options.Listen(IPAddress.Loopback, 0, listen => { listen.Protocols = HttpProtocols.Http1; httpListener = listen; });
            options.Listen(IPAddress.Loopback, 0, listen => { listen.Protocols = HttpProtocols.Http2; grpcListener = listen; });
        });
        var connectionString = $"Data Source=push-listening-{Guid.NewGuid():n};Mode=Memory;Cache=Shared";
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, PushGrpcAuthenticationHandler>("Test", _ => { });
        builder.Services.AddAuthorization(options => {
            foreach (var policy in new[] { PushPolicies.Create, PushPolicies.List, PushPolicies.Delete, PushPolicies.Send })
                options.AddPolicy(policy, p => p.RequireAuthenticatedUser().RequireClaim("permission", policy));
        });
        builder.Services.AddDbContextFactory<PushGrpcDbContext>(options => options.UseSqlite(connectionString).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        builder.Services.AddRepository<SchemataPushSubscription, EfCoreRepository<PushGrpcDbContext, SchemataPushSubscription>>();
        var resourceRegistry = new ResourceRegistry();
        resourceRegistry.Add(new(typeof(SchemataPushSubscription)), []);
        resourceRegistry.Add(new(typeof(TestSubject)), []);
        builder.Services.TryAddSingleton(resourceRegistry);
        builder.Services.TryAddSingleton<IResourceTypeResolver, DefaultResourceTypeResolver>();
        if (transportFirst) builder.Services.AddSchemataPushHttp();
        if (schemata) {
            builder.UseSchemata(schema => {
                schema.UseAuthentication((AuthenticationBuilder _) => { });
                schema.UsePush().MapHttp().MapHttp().UseGrpc();
            });
        } else {
            builder.Services.AddSchemataPush();
            builder.Services.AddControllers();
            builder.Services.AddSchemataJsonSerializer();
            builder.Services.AddSchemataJsonTraits();
            builder.Services.AddSchemataGrpcTransport();
            builder.Services.AddSchemataPushHttp();
            builder.Services.AddSchemataPushGrpc();
        }

        builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataPushSubscription>, AdviceAddSubscriptionName>());
        var receiver = new RecordingTransport("ok");
        builder.Services.AddKeyedSingleton<IPushTransport>("ok", receiver);
        builder.Services.AddKeyedSingleton<IPushTransport>("later", new RecordingTransport("later"));
        WireBindings.Register(builder.Services, "ok", "later");
        builder.Services.AddSingleton<IPushSubscriptionMembershipPolicy, AllowWireMembership>();
        builder.Services.AddSingleton<IPushAudiencePolicy, AllowTestBroadcast>();
        builder.Services.AddKeyedSingleton<IPushControlPolicy>("ok", new StandardSendControlPolicy());
        builder.Services.AddKeyedSingleton<IPushControlPolicy>("later", new StandardSendControlPolicy());
        builder.Services.AddKeyedSingleton<IPushSubscriptionControlPolicy>("fcm", new PersonalSubscriptionPolicy());

        await using var app = builder.Build();
        using (var scope = app.Services.CreateScope()) {
            await scope.ServiceProvider.GetRequiredService<PushGrpcDbContext>().Database.EnsureCreatedAsync();
            await WireBindings.EnrollAsync(scope.ServiceProvider, ["ok", "later"], ["news"]);
        }
        if (!schemata) {
            app.UseSchemataExceptionHandler();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapControllers();
            app.MapSchemataPushGrpc();
        }

        await app.StartAsync();
        try {
            var httpAddress = new Uri($"http://{httpListener!.IPEndPoint}");
            var grpcAddress = new Uri($"http://{grpcListener!.IPEndPoint}");
            using var http  = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = httpAddress };
            http.DefaultRequestHeaders.Add("X-Owner", "users/alice");
            http.DefaultRequestHeaders.Add("X-Permissions", string.Join(",", PushPolicies.Create, PushPolicies.List, PushPolicies.Delete, PushPolicies.Send));
            var create = await http.PostAsync("/v1/push/subscriptions", Json("""{"provider":"fcm","provider_key":"local-secret"}"""));
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            Assert.DoesNotContain("local-secret", await create.Content.ReadAsStringAsync());

            using var grpcHttp = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            grpcHttp.DefaultRequestHeaders.Add("X-Owner", "users/alice");
            grpcHttp.DefaultRequestHeaders.Add("X-Permissions", string.Join(",", PushPolicies.List, PushPolicies.Send));
            using var channel = GrpcChannel.ForAddress(grpcAddress, new() { HttpClient = grpcHttp });
            var model         = app.Services.GetRequiredService<PushGrpcModel>();
            var invoker       = channel.CreateCallInvoker();

            using var list = invoker.AsyncUnaryCall(model.List, null, new(), new ListPushSubscriptionsQuery());
            Assert.Equal("fcm", Assert.Single((await list.ResponseAsync).Subscriptions).Provider);

            var payloadBytes = """{"title":"outer","data":{"title":"inner","items":[1,2.5,null]}}"""u8.ToArray();
            var payloadB64   = Convert.ToBase64String(payloadBytes);
            var sent = await http.PostAsync("/v1/push/subscriptions:send", Json($$$"""
                {"id":"listen-http","mode":"immediate","content":{"contract":"push.json.v1","media_type":"application/json","bytes":"{{{payloadB64}}}"},
                 "target":{"kind":"topic","topic":"news"},
                 "options":{"priority":"low","time_to_live":"00:00:30"}}
                """));
            sent.EnsureSuccessStatusCode();

            using var send = invoker.AsyncUnaryCall(model.Send, null, new(), new SendPushCommand {
                Id        = "listen-grpc",
                Mode      = PushWireMode.Immediate,
                Content   = new() { Contract = PushConstants.Content.Json, MediaType = PushConstants.MediaTypes.Json, Bytes = payloadBytes },
                Target    = new() { Kind = PushTargetKind.Topic, Topic = "news" },
                Options   = new() { Priority = PushPriority.Low, TimeToLive = TimeSpan.FromSeconds(30) },
            });
            var result = await send.ResponseAsync;
            var inputs = receiver.Deliveries.ToArray();
            Assert.Equal(new[] { "listen-http", "listen-grpc" }, inputs.Select(input => input.Delivery.NotificationId));
            foreach (var input in inputs) {
                Assert.Equal(payloadBytes, input.Delivery.Content.Bytes.ToArray());
                Assert.Equal("pushSubscriptions/wire-ok", input.Delivery.Endpoint.Reference);
                Assert.Equal("news", input.Delivery.Topic);
                Assert.Equal(PushPriority.Low, input.Delivery.Options.Priority);
                Assert.Equal(TimeSpan.FromSeconds(30), input.Delivery.Options.TimeToLive);
            }

            Assert.Equal(TransportStatus.TransientFailure, result.Report!.Outcomes.Single(o => o.Endpoint!.Provider == "later").Status);
        } finally {
            await app.StopAsync();
        }
    }

    private static StringContent Json(string text) => new(text, Encoding.UTF8, "application/json");
}
