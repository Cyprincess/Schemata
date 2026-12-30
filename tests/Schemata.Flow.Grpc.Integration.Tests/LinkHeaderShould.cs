using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using ProtoBuf;
using ProtoBuf.Meta;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Tests.FlowTransport;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Transport.Grpc;
using Schemata.Transport.Grpc.Proto;
using Schemata.Abstractions.Linking;
using Schemata.Transport.Http.Linking;
using Xunit;

namespace Schemata.Flow.Grpc.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class LinkHeaderShould(FlowWebAppFactory grpc) : IClassFixture<FlowWebAppFactory>
{
    [Fact]
    public async Task Grpc_Get_Carries_No_Link_Header() {
        var (process, _, _) = await FlowLinkSeed.SeedAsync(grpc.Services);

        var model = RuntimeTypeModel.Create();
        model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(GetRequest));
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(SchemataProcess));
        var descriptor = ResourceNameDescriptor.ForType<SchemataProcess>();
        var method = new Method<GetRequest, SchemataProcess>(
            MethodType.Unary,
            GrpcResourceNaming.ServiceFullName(typeof(SchemataProcess)),
            GrpcResourceNaming.MethodName(descriptor, Operations.Get),
            GrpcMarshallers.Create<GetRequest>(model),
            GrpcMarshallers.Create<SchemataProcess>(model));

        using var call = grpc.CreateGrpcChannel().CreateCallInvoker()
                               .AsyncUnaryCall(method, null, new(), new GetRequest { CanonicalName = $"processes/{process}" });
        Assert.Equal($"processes/{process}", (await call.ResponseAsync).CanonicalName);

        var headers = await call.ResponseHeadersAsync;
        Assert.DoesNotContain(headers, entry => string.Equals(entry.Key, LinkHeader.Name, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Grpc_Token_And_Transition_Links_Replay_Canonical_Associations() {
        var (process, token, transition) = await FlowLinkSeed.SeedAsync(grpc.Services);
        var model = RuntimeTypeModel.Create();
        model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(GetRequest));
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(SchemataProcess));
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(SchemataProcessToken));
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(SchemataProcessTransition));
        using var channel = grpc.CreateGrpcChannel();
        async Task<(TEntity Entity, IReadOnlyList<WebLink> Links)> Get<TEntity>(string name) where TEntity : class, ICanonicalName {
            var descriptor = ResourceNameDescriptor.ForType<TEntity>();
            var method = new Method<GetRequest, TEntity>(MethodType.Unary, GrpcResourceNaming.ServiceFullName(typeof(TEntity)),
                GrpcResourceNaming.MethodName(descriptor, Operations.Get), GrpcMarshallers.Create<GetRequest>(model), GrpcMarshallers.Create<TEntity>(model));
            using var call = channel.CreateCallInvoker().AsyncUnaryCall(method, null, new(), new() { CanonicalName = name });
            var entity = await call.ResponseAsync;
            return (entity, LinkHeader.Parse(string.Join(", ", call.GetTrailers().Where(entry => entry.Key == "link").Select(entry => entry.Value))));
        }
        var tokenResult = await Get<SchemataProcessToken>($"processes/{process}/tokens/{token}");
        Assert.Equal($"processes/{process}", tokenResult.Entity.Process);
        var owner = Assert.Single(tokenResult.Links, link => link.Title == "process");
        Assert.Equal("/" + GrpcResourceNaming.ServiceFullName(typeof(SchemataProcess)) + "/GetProcess", owner.Target);
        Assert.Equal($"processes/{process}", owner.Extensions!["name"]);
        Assert.Equal(owner.Extensions["name"], (await Get<SchemataProcess>(owner.Extensions["name"])).Entity.CanonicalName);
        var spawner = Assert.Single(tokenResult.Links, link => link.Title == "spawner");
        Assert.Equal(tokenResult.Entity.CanonicalName, (await Get<SchemataProcessToken>(spawner.Extensions!["name"])).Entity.CanonicalName);
        var transitionResult = await Get<SchemataProcessTransition>($"processes/{process}/transitions/{transition}");
        Assert.Equal($"processes/{process}", transitionResult.Entity.Process);
        var associated = Assert.Single(transitionResult.Links, link => link.Title == "token");
        Assert.Equal(tokenResult.Entity.CanonicalName, (await Get<SchemataProcessToken>(associated.Extensions!["name"])).Entity.CanonicalName);
        Assert.Equal($"processes/{process}", Assert.Single(transitionResult.Links, link => link.Title == "process").Extensions!["name"]);
    }

}
