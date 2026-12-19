using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Resource;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Push.Foundation.Features;
using Schemata.Push.Grpc.Features;
using Schemata.Push.Grpc.Integration.Tests.Fixtures;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Transport.Grpc.Features;
using Xunit;

namespace Schemata.Push.Grpc.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class PushGrpcFeatureShould
{
    [Fact]
    public void UseGrpc_Registers_Grpc_And_Transport_Features() {
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UsePush<CustomSubscription>().UseGrpc();

        Assert.True(builder.HasFeature<SchemataPushGrpcFeature>());
        Assert.True(builder.HasFeature<SchemataTransportGrpcFeature>());
        Assert.True(builder.HasFeature<SchemataPushFeature<CustomSubscription>>());
        Assert.True(builder.HasFeature<SchemataPushFeature>());

        var standalone = new ServiceCollection();
        standalone.AddSchemataPushGrpc();
        using var provider = standalone.BuildServiceProvider();
        Assert.Null(provider.GetService<Schemata.Transport.Grpc.Interceptors.ExceptionMappingInterceptor>());
    }

    [Fact]
    public async Task UseGrpc_Maps_Endpoints_And_Preserves_Expired_Status() {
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
        builder.Services.AddDbContextFactory<PushGrpcDbContext>(options =>
            options.UseSqlite(connectionString).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        builder.Services.AddRepository<SchemataPushSubscription, EfCoreRepository<PushGrpcDbContext, SchemataPushSubscription>>();
        var resourceRegistry = new ResourceRegistry();
        resourceRegistry.Add(new(typeof(SchemataPushSubscription)), []);
        resourceRegistry.Add(new(typeof(TestSubject)), []);
        builder.Services.TryAddSingleton(resourceRegistry);
        builder.Services.TryAddSingleton<IResourceTypeResolver, DefaultResourceTypeResolver>();
        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataPushSubscription>, AdviceAddSubscriptionName>());
        builder.Services.AddSingleton<IPushTransport>(new RecordingTransport("ok"));
        builder.Services.AddSingleton<IPushTransport>(new RecordingTransport("expired"));

        builder.UseSchemata(schema => {
            schema.UseAuthentication((AuthenticationBuilder _) => { });
            schema.UsePush().UseGrpc();
        });

        await using var app = builder.Build();
        using (var scope = app.Services.CreateScope()) {
            await scope.ServiceProvider.GetRequiredService<PushGrpcDbContext>().Database.EnsureCreatedAsync();
        }

        await app.StartAsync();
        try {
            var grpcAddress = new Uri($"http://{grpcListener!.IPEndPoint}");
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            http.DefaultRequestHeaders.Add("X-Owner", "users/operator");
            http.DefaultRequestHeaders.Add("X-Permissions", PushPolicies.Send);
            using var channel = GrpcChannel.ForAddress(grpcAddress, new() { HttpClient = http });
            var model = app.Services.GetRequiredService<PushGrpcModel>();
            using var call = channel.CreateCallInvoker().AsyncUnaryCall(model.Send, null, new(), new SendPushCommand {
                MessageJson = "{\"title\":\"hi\"}",
                TargetKind  = PushTargetKind.Broadcast,
            });
            var result = await call.ResponseAsync;

            var ok = Assert.Single(result.Outcomes, o => o.Transport == "ok");
            Assert.Equal(TransportStatus.Sent, ok.Status);
            var expired = Assert.Single(result.Outcomes, o => o.Transport == "expired");
            Assert.Equal(TransportStatus.Expired, expired.Status);
            Assert.Equal("subscription expired", expired.Error);
        } finally {
            await app.StopAsync();
        }
    }

    private sealed class CustomSubscription : SchemataPushSubscription;
}
