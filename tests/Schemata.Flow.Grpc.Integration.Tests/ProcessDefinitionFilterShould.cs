using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ProtoBuf;
using ProtoBuf.Meta;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Dispatch.Advisors;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Flow.Grpc.Wire;
using Schemata.Tests.FlowTransport;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Builders;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Flow.StateMachine;
using Schemata.Flow.StateMachine.Extensions;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Transport.Grpc;
using Schemata.Transport.Grpc.Proto;
using Schemata.Transport.Http.Linking;
using Xunit;
using FlowModels = Schemata.Flow.Skeleton.Models;
using ListProcessDefinitionsQuery = Schemata.Flow.Foundation.Commands.ListProcessDefinitionsQuery;

namespace Schemata.Flow.Grpc.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class ProcessDefinitionFilterShould(FlowWebAppFactory fixture) : IClassFixture<FlowWebAppFactory>
{
    [Fact]
    public async Task Grpc_Filters_Ordinally_And_Replays_Full_Definitions_Rpc_With_Inputs() {
        var name = await FlowTransportDefinitions.Register(fixture.Services);
        var model = RuntimeTypeModel.Create();
        model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(GetRequest));
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(SchemataProcess));
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(ProcessDefinitionInfo));
        SchemataProtoModelConfigurator.ConfigureListTypes(model, [(typeof(ProcessDefinitionInfo), typeof(ProcessDefinitionInfo))]);
        using var channel = fixture.CreateGrpcChannel();
        var invoker = channel.CreateCallInvoker();
        var definitions = new Method<ListProcessDefinitionsRequest, ListResultBase<ProcessDefinitionInfo, ProcessDefinitionInfo>>(
            MethodType.Unary, "schemata.flow.v1.ProcessDefinitionService", "ListProcessDefinitions",
            GrpcMarshallers.Create<ListProcessDefinitionsRequest>(model),
            GrpcMarshallers.Create<ListResultBase<ProcessDefinitionInfo, ProcessDefinitionInfo>>(model));
        async Task<string[]> Names(string? filter, string? version = null) {
            using var call = invoker.AsyncUnaryCall(definitions, null, new(), new() { DefinitionName = filter, DefinitionVersion = version });
            var result = await call.ResponseAsync;
            // Protobuf omits an empty repeated field; this nullable envelope leaves it unset on read.
            return result.Entities?.Select(row => row.CanonicalName!).OrderBy(value => value, StringComparer.Ordinal).ToArray() ?? [];
        }
        Assert.Equal(new[] { $"definitions/{name}/versions/one", $"definitions/{name}/versions/two" }, await Names(name));
        var expected = new[] { $"definitions/{name}/versions/two" };
        Assert.Equal(expected, await Names(name, "two"));
        Assert.Empty(await Names(name.ToUpperInvariant()));
        Assert.Empty(await Names(name, "TWO"));
        Assert.Empty(await Names(string.Empty));
        var versionOnly = await Names(null, "two");
        Assert.Contains($"definitions/{name}/versions/two", versionOnly);
        Assert.Contains($"definitions/{name}-other/versions/two", versionOnly);
        Assert.DoesNotContain(versionOnly, value => value.EndsWith("/one", StringComparison.Ordinal));
        Assert.Contains(expected[0], await Names(null));
        var descriptor = ResourceNameDescriptor.ForType<SchemataProcess>();
        var get = new Method<GetRequest, SchemataProcess>(MethodType.Unary,
            GrpcResourceNaming.ServiceFullName(typeof(SchemataProcess)), GrpcResourceNaming.MethodName(descriptor, Operations.Get),
            GrpcMarshallers.Create<GetRequest>(model), GrpcMarshallers.Create<SchemataProcess>(model));
        using var process = invoker.AsyncUnaryCall(get, null, new(), new() { CanonicalName = $"processes/{name}" });
        Assert.Equal($"processes/{name}", (await process.ResponseAsync).CanonicalName);
        var links = LinkHeader.Parse(string.Join(", ", process.GetTrailers().Where(entry => entry.Key == "link").Select(entry => entry.Value)));
        var link = Assert.Single(links, value => value.Title == "definitions");
        Assert.Equal("/schemata.flow.v1.ProcessDefinitionService/ListProcessDefinitions", link.Target);
        Assert.Equal(name, link.Extensions!["definition_name"]);
        Assert.Equal("two", link.Extensions["definition_version"]);
        Assert.Equal(expected, await Names(link.Extensions["definition_name"], link.Extensions["definition_version"]));
        Assert.DoesNotContain(links, value => value.Target.Contains("GetDefinition", StringComparison.Ordinal)
            || value.Target.Contains("Catch", StringComparison.Ordinal) || value.Title is "parent" or "children");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Return_The_Complete_Advised_Graph_Over_Grpc(bool filtered) {
        var advisor = new FlowTransportDefinitions.CatalogueAdvisor();
        var factory = new FlowWebAppFactory(FlowDispatchMode.Default, clientConfigure: services =>
            services.AddSingleton<IRequestPipelineAdvisor<ListProcessDefinitionsQuery, IReadOnlyList<ProcessDefinitionInfo>>>(advisor));
        await factory.RunAsync(async ct => {
            await FlowTransportDefinitions.RegisterCatalogueAsync(factory.Services);
            var direct = await FlowTransportDefinitions.QueryCatalogueAsync(factory.Services, ct);
            Assert.Equal(1, advisor.Count);
            var expected = JsonSerializer.SerializeToElement(direct);

            var model = RuntimeTypeModel.Create();
            model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
            SchemataProtoModelConfigurator.ConfigureType(model, typeof(ListProcessDefinitionsRequest));
            SchemataProtoModelConfigurator.ConfigureListTypes(model, [(typeof(ProcessDefinitionInfo), typeof(ProcessDefinitionInfo))]);
            var method = new Method<ListProcessDefinitionsRequest, ListResultBase<ProcessDefinitionInfo, ProcessDefinitionInfo>>(
                MethodType.Unary, "schemata.flow.v1.ProcessDefinitionService", "ListProcessDefinitions",
                GrpcMarshallers.Create<ListProcessDefinitionsRequest>(model),
                GrpcMarshallers.Create<ListResultBase<ProcessDefinitionInfo, ProcessDefinitionInfo>>(model));
            using var channel = factory.CreateGrpcChannel();
            var request = filtered
                ? new ListProcessDefinitionsRequest { DefinitionName = "labelled-catalogue", DefinitionVersion = "2" }
                : new ListProcessDefinitionsRequest();
            using var call = channel.CreateCallInvoker().AsyncUnaryCall(method, null, new(cancellationToken: ct), request);

            var versions = (await call.ResponseAsync).Entities!;
            var row = Assert.Single(versions);
            Assert.Equal(2, advisor.Count);
            Assert.Equal(("definitions/labelled-catalogue/versions/2", "2", "Reviewed: Order review", "Review the order."),
                (row.CanonicalName, row.Version, row.DisplayName, row.Description));
            Assert.Equal(("Révision", "Examiner la commande."), (row.DisplayNames!["fr"], row.Descriptions!["fr"]));

            Assert.Equal([
                ("Begin", "StartEvent"), ("Review", "UserTask"), ("AwaitReview", "EventBasedGateway"),
                ("CatchApproval", "FlowEvent"), ("ReviewApproved", "FlowEvent"), ("Archival", "EventSubProcess"),
                ("BeginArchive", "StartEvent"), ("Archive", "NoneTask"), ("EndArchive", "EndEvent"), ("Done", "EndEvent"),
            ], row.Elements.Select(element => (element.Name, element.Kind)));
            var elements = row.Elements.ToDictionary(element => element.Name!, StringComparer.Ordinal);
            var begin = elements["Begin"];
            Assert.Equal(("StartEvent", EventPosition.Start, "Begin review", "Start processing", "Début", "Commencer la révision."),
                (begin.Kind, begin.Position, begin.DisplayName, begin.Description, begin.DisplayNames!["fr"], begin.Descriptions!["fr"]));
            var review = elements["Review"];
            Assert.Equal(("UserTask", LoopKind.Standard, "Review", "Review the data.", "Contrôle", "Contrôler les données."),
                (review.Kind, review.Loop, review.DisplayName, review.Description, review.DisplayNames!["fr"], review.Descriptions!["fr"]));
            Assert.Equal("EventBasedGateway", elements["AwaitReview"].Kind);
            var caught = elements["CatchApproval"];
            Assert.Equal((EventPosition.IntermediateCatch, "Approval", "Message", "Attente"),
                (caught.Position, caught.Trigger, caught.TriggerKind, caught.DisplayNames!["fr"]));
            var boundary = elements["ReviewApproved"];
            Assert.Equal((EventPosition.Boundary, "Review", "Approval", "Message", false),
                (boundary.Position, boundary.AttachedTo, boundary.Trigger, boundary.TriggerKind, boundary.Interrupting));
            Assert.Equal(("EventSubProcess", true), (elements["Archival"].Kind, elements["Archival"].TriggeredByEvent));
            Assert.Equal((EventPosition.Start, "Approval", "Message"),
                (elements["BeginArchive"].Position, elements["BeginArchive"].Trigger, elements["BeginArchive"].TriggerKind));
            Assert.Equal("NoneTask", elements["Archive"].Kind);
            Assert.Equal(EventPosition.End, elements["EndArchive"].Position);
            Assert.All(new[] { "BeginArchive", "Archive", "EndArchive" }, name => Assert.Equal("Archival", elements[name].Scope));
            Assert.Equal((EventPosition.End, true), (elements["Done"].Position, elements["Done"].IsTerminate));

            Assert.Equal([
                ("Begin", "Review", false, true), ("Review", "AwaitReview", true, false),
                ("AwaitReview", "CatchApproval", false, false), ("CatchApproval", "Archival", false, false),
                ("ReviewApproved", "Done", false, false), ("Archival", "Done", false, false),
                ("BeginArchive", "Archive", false, false), ("Archive", "EndArchive", false, false),
            ], row.Flows.Select(flow => (flow.Source, flow.Target, flow.IsDefault, flow.IsConditional)));
            var openReview = row.Flows[0];
            Assert.Equal(("Open review", "Move into review.", "Ouvrir", "Passer au contrôle."),
                (openReview.DisplayName, openReview.Description, openReview.DisplayNames!["fr"], openReview.Descriptions!["fr"]));
            var approval = Assert.Single(row.Messages);
            Assert.Equal(("Approval", "Approval", "Review approval.", "Accord", "Accorder la révision."),
                (approval.Name, approval.DisplayName, approval.Description, approval.DisplayNames!["fr"], approval.Descriptions!["fr"]));
            var actual = JsonSerializer.SerializeToElement(versions);
            Assert.True(JsonElement.DeepEquals(expected, actual), $"Expected: {expected}{Environment.NewLine}Actual: {actual}");
        });
    }

    [Theory]
    [InlineData(FlowDispatchMode.Default)]
    [InlineData(FlowDispatchMode.RabbitMqAfter)]
    public async Task Paginate_Processes_Filter_Definitions_And_Deliver_String_Payloads(FlowDispatchMode mode) {
        var observed = new ConcurrentQueue<FlowTransportDefinitions.CatchObservation>();
        var factory = new FlowWebAppFactory(mode, workerConfigure: services => FlowTransportDefinitions.ConfigureCatch(services, observed));
        await factory.RunAsync(async ct => {
            const string defName = FlowTransportDefinitions.CatchDefinition;
            await FlowTransportDefinitions.RegisterCatchAsync(factory, ct);

            var model = RuntimeTypeModel.Create();
            model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
            SchemataProtoModelConfigurator.ConfigureType(model, typeof(ListRequest));
            SchemataProtoModelConfigurator.ConfigureType(model, typeof(SchemataProcess));
            SchemataProtoModelConfigurator.ConfigureType(model, typeof(ProcessSnapshot));
            SchemataProtoModelConfigurator.ConfigureType(model, typeof(ProcessDefinitionInfo));
            SchemataProtoModelConfigurator.ConfigureType(model, typeof(ListProcessDefinitionsRequest));
            SchemataProtoModelConfigurator.ConfigureType(model, typeof(StartProcessInstanceRequest));
            SchemataProtoModelConfigurator.ConfigureType(model, typeof(FlowModels.CompleteActivityRequest));
            SchemataProtoModelConfigurator.ConfigureType(model, typeof(FlowModels.CorrelateMessageRequest));
            SchemataProtoModelConfigurator.ConfigureType(model, typeof(FlowModels.ThrowSignalRequest));
            SchemataProtoModelConfigurator.ConfigureType(model, typeof(EmptyResourceResponse));
            SchemataProtoModelConfigurator.ConfigureListTypes(model, [
                (typeof(ProcessDefinitionInfo), typeof(ProcessDefinitionInfo)),
                (typeof(SchemataProcess), typeof(SchemataProcess)),
            ]);

            using var channel = factory.CreateGrpcChannel();
            var invoker       = channel.CreateCallInvoker();
            var options       = new CallOptions(cancellationToken: ct);
            var procDesc      = ResourceNameDescriptor.ForType<SchemataProcess>();
            var procService   = GrpcResourceNaming.ServiceFullName(typeof(SchemataProcess));

            var listDefsMethod = new Method<ListProcessDefinitionsRequest, ListResultBase<ProcessDefinitionInfo, ProcessDefinitionInfo>>(
                MethodType.Unary, "schemata.flow.v1.ProcessDefinitionService", "ListProcessDefinitions",
                GrpcMarshallers.Create<ListProcessDefinitionsRequest>(model),
                GrpcMarshallers.Create<ListResultBase<ProcessDefinitionInfo, ProcessDefinitionInfo>>(model));
            using (var defsCall = invoker.AsyncUnaryCall(listDefsMethod, null, options, new() { DefinitionName = defName })) {
                var defsRes = await defsCall.ResponseAsync;
                Assert.Equal(
                    [$"definitions/{defName}/versions/one", $"definitions/{defName}/versions/two"],
                    defsRes.Entities!.Select(e => e.CanonicalName!).OrderBy(n => n, StringComparer.Ordinal).ToArray());
            }

            var startMethod = new Method<StartProcessInstanceRequest, SchemataProcess>(
                MethodType.Unary, procService, GrpcResourceNaming.CustomMethodName(procDesc, "start"),
                GrpcMarshallers.Create<StartProcessInstanceRequest>(model),
                GrpcMarshallers.Create<SchemataProcess>(model));
            var completeMethod = new Method<FlowModels.CompleteActivityRequest, ProcessSnapshot>(
                MethodType.Unary, procService, GrpcResourceNaming.CustomMethodName(procDesc, "complete"),
                GrpcMarshallers.Create<FlowModels.CompleteActivityRequest>(model),
                GrpcMarshallers.Create<ProcessSnapshot>(model));
            var listProcMethod = new Method<ListRequest, ListResultBase<SchemataProcess, SchemataProcess>>(
                MethodType.Unary, procService, GrpcResourceNaming.MethodName(procDesc, Operations.List),
                GrpcMarshallers.Create<ListRequest>(model),
                GrpcMarshallers.Create<ListResultBase<SchemataProcess, SchemataProcess>>(model));
            var correlateMethod = new Method<FlowModels.CorrelateMessageRequest, ProcessSnapshot>(
                MethodType.Unary, procService, GrpcResourceNaming.CustomMethodName(procDesc, "correlate"),
                GrpcMarshallers.Create<FlowModels.CorrelateMessageRequest>(model),
                GrpcMarshallers.Create<ProcessSnapshot>(model));
            var signalMethod = new Method<FlowModels.ThrowSignalRequest, EmptyResourceResponse>(
                MethodType.Unary, procService, GrpcResourceNaming.CustomMethodName(procDesc, "signal"),
                GrpcMarshallers.Create<FlowModels.ThrowSignalRequest>(model),
                GrpcMarshallers.Create<EmptyResourceResponse>(model));

            var grpcProcessNames = new List<string>();
            for (var i = 0; i < 3; i++) {
                using var startCall = invoker.AsyncUnaryCall(startMethod, null, options, new() { DefinitionName = defName, DefinitionVersion = "two" });
                var proc = await startCall.ResponseAsync;
                grpcProcessNames.Add(proc.CanonicalName!);

                using var completeCall = invoker.AsyncUnaryCall(completeMethod, null, options, new() { CanonicalName = proc.CanonicalName });
                _ = await completeCall.ResponseAsync;
            }

            var grpcCollected = new List<string>();
            string? grpcToken = null;
            var grpcPages     = 0;
            do {
                using var listCall = invoker.AsyncUnaryCall(listProcMethod, null, options, new() { PageSize = 2, PageToken = grpcToken });
                var page = await listCall.ResponseAsync;
                if (page.Entities is not null) {
                    grpcCollected.AddRange(page.Entities.Select(e => e.CanonicalName!));
                }

                grpcToken = page.NextPageToken;
                grpcPages++;
            } while (!string.IsNullOrEmpty(grpcToken));

            Assert.Equal(2, grpcPages);
            Assert.Equal(grpcProcessNames.OrderBy(n => n, StringComparer.Ordinal),
                grpcCollected.OrderBy(n => n, StringComparer.Ordinal));

            using (var corrCall = invoker.AsyncUnaryCall(correlateMethod, null, options, new() {
                CanonicalName = grpcProcessNames[0],
                MessageName   = nameof(FlowTransportDefinitions.CatchPayloadProcess.AcceptMsg),
                Payload       = """{"count":3}""",
            })) {
                var snap = await corrCall.ResponseAsync;
                Assert.Equal(grpcProcessNames[0], snap.Process.CanonicalName);
                Assert.Equal("Completed", snap.Process.State);
            }
            Assert.True(observed.TryDequeue(out var message));
            Assert.Empty(observed);
            Assert.Equal(grpcProcessNames[0], message.Process);
            Assert.Equal("AcceptMsg", message.Trigger);
            Assert.Equal(3, Assert.IsType<FlowTransportDefinitions.CatchCountPayload>(message.Payload).Count);

            using (var sigCall = invoker.AsyncUnaryCall(signalMethod, null, options, new() {
                SignalName = nameof(FlowTransportDefinitions.CatchPayloadProcess.AcceptSig),
                Payload    = """{"count":11}""",
            })) {
                _ = await sigCall.ResponseAsync;
            }

            var deliveries = observed.ToArray();
            Assert.Equal(grpcProcessNames.Skip(1).Order(StringComparer.Ordinal),
                deliveries.Select(delivery => delivery.Process).Order(StringComparer.Ordinal));
            Assert.All(deliveries, delivery => {
                Assert.Equal("AcceptSig", delivery.Trigger);
                Assert.Equal(11, Assert.IsType<FlowTransportDefinitions.CatchCountPayload>(delivery.Payload).Count);
            });

            if (factory.Broker is { } broker) {
                var requests = broker.Requests;
                Assert.NotEmpty(requests);
                foreach (var request in requests) {
                    Assert.Equal(request.DeliveryTag, await broker.WaitForAckAsync(request.DeliveryTag, BrokerPair.Timeout, ct));
                }
            }
        });
    }
}
