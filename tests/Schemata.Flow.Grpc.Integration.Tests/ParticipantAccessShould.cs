using System;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Grpc.Net.Client;
using ProtoBuf.Grpc.Client;
using Schemata.Abstractions.Resource;
using Schemata.Resource.Grpc;
using Schemata.Resource.Grpc.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Flow.Foundation;
using Schemata.Tests.FlowTransport;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;
using global::Grpc.Core;
using ProtoBuf;
using ProtoBuf.Meta;
using Schemata.Common;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Transport.Grpc;
using Schemata.Transport.Grpc.Proto;

namespace Schemata.Flow.Grpc.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class ParticipantAccessShould(ParticipantWebAppFactory fixture) : IClassFixture<ParticipantWebAppFactory>
{
    [Fact]
    public async Task Filter_Reads_Before_Pagination_And_Omit_Unauthorized_Processes() {
        var subject = "users/participant";
        var admin = Principal("users/admin", "start", "administer");
        SchemataProcess allowed;
        SchemataProcess hidden;
        using (var scope = fixture.Services.CreateScope()) {
            var services = scope.ServiceProvider;
            await services.GetRequiredService<IProcessRegistry>().RegisterAsync<ReplacementFlow>(configure: c => c.Name = "participants");
            var runner = services.GetRequiredService<FlowRunner>();
            hidden = await runner.StartAsync("participants", null, admin, default);
            allowed = await runner.StartAsync("participants", null, admin, default);
            await services.GetRequiredService<FlowParticipantManager>().GrantAsync(allowed.CanonicalName!, subject, ProcessParticipationKind.Participation, admin);
        }
        using var client = Client(subject);
        using (var channel = GrpcChannel.ForAddress("http://localhost", new() { HttpClient = client })) {
            var clients = ResourceTestClients.Create(fixture.Services);
            var grpc = channel.CreateGrpcService<IResourceService<SchemataProcess, SchemataProcess, SchemataProcess, SchemataProcess>>(clients);
            var listed = await grpc.ListAsync(new() { PageSize = 1 });
            Assert.Equal(allowed.CanonicalName, Assert.Single(listed.Entities!).CanonicalName);
            Assert.Equal(1, listed.TotalSize);
            Assert.Equal(allowed.Uid, (await grpc.GetAsync(new() { CanonicalName = allowed.CanonicalName })).Uid);
            var denied = await Assert.ThrowsAsync<global::Grpc.Core.RpcException>(() => grpc.GetAsync(new() { CanonicalName = hidden.CanonicalName }).AsTask());
            Assert.Equal(global::Grpc.Core.StatusCode.PermissionDenied, denied.StatusCode);
        }
    }

    [Fact]
    public async Task Enforce_Eligibility_On_Grpc_Mutation_Then_Commit_Allowed_Transition() {
        var actor = "users/grpc-actor";
        var admin = Principal("users/grpc-admin", "start", "administer");
        SchemataProcess process;
        string token;
        using (var scope = fixture.Services.CreateScope()) {
            var services = scope.ServiceProvider;
            await services.GetRequiredService<IProcessRegistry>().RegisterAsync<OriginalFlow>(configure: c => c.Name = "grpc-participant");
            process = await services.GetRequiredService<FlowRunner>().StartAsync("grpc-participant", null, admin, default);
            token = (await services.GetRequiredService<IRepository<SchemataProcessToken>>().FirstOrDefaultAsync(q => q.Where(t => t.Process == process.CanonicalName)))!.CanonicalName!;
        }
        using var client = Client(actor);
        client.DefaultRequestHeaders.Add("X-Permissions", "schemata-process.complete");
        using var channel = GrpcChannel.ForAddress("http://localhost", new() { HttpClient = client });
        var model = RuntimeTypeModel.Create();
        model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(Skeleton.Models.CompleteActivityRequest));
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(ProcessSnapshot));
        var method = new Method<Skeleton.Models.CompleteActivityRequest, ProcessSnapshot>(MethodType.Unary,
            GrpcResourceNaming.ServiceFullName(typeof(SchemataProcess)),
            GrpcResourceNaming.CustomMethodName(ResourceNameDescriptor.ForType<SchemataProcess>(), "complete"),
            GrpcMarshallers.Create<Skeleton.Models.CompleteActivityRequest>(model), GrpcMarshallers.Create<ProcessSnapshot>(model));
        async Task<ProcessSnapshot> Complete() {
            using var call = channel.CreateCallInvoker().AsyncUnaryCall(method, null, new(), new Skeleton.Models.CompleteActivityRequest { CanonicalName = process.CanonicalName, Token = token });
            return await call.ResponseAsync;
        }
        var denied = await Assert.ThrowsAsync<RpcException>(Complete);
        Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);
        using (var scope = fixture.Services.CreateScope()) {
            await scope.ServiceProvider.GetRequiredService<FlowParticipantManager>().GrantAsync(process.CanonicalName!, actor, ProcessParticipationKind.Eligibility, admin, token);
        }
        Assert.Equal("Completed", (await Complete()).Process.State);
    }

    private HttpClient Client(string subject) {
        var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Add("X-Subject", subject);
        return client;
    }

    private static ClaimsPrincipal Principal(string subject, params string[] operations) => new(new ClaimsIdentity(
        new[] { new Claim("sub", subject) }.Concat(operations.Select(op => new Claim("permission", "schemata-process." + op))), ParticipantAuthentication.SchemeName));
}
