using Grpc.AspNetCore.Server.Model;
using Grpc.Core;
using ProtoBuf;
using ProtoBuf.Meta;
using Schemata.Messaging.Skeleton;
using Schemata.Transport.Grpc.Proto;

namespace Schemata.Transport.Grpc;

internal sealed class StreamGrpcModel
{
    public RuntimeTypeModel Model { get; } = RuntimeTypeModel.Create();

    public StreamGrpcModel() {
        Model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
    }
}

internal sealed class StreamRegistration<TRequest, TItem>(StreamGrpcModel streams, string serviceName, string methodName)
    : IServiceMethodProvider<StreamService<TRequest, TItem>>
    where TRequest : class, IStreamRequest<TItem> where TItem : class
{
    public void OnServiceMethodDiscovery(ServiceMethodProviderContext<StreamService<TRequest, TItem>> context) {
        var model = streams.Model;
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(TRequest));
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(TItem));
        var method = new Method<TRequest, TItem>(MethodType.ServerStreaming, serviceName, methodName,
            GrpcMarshallers.Create<TRequest>(model), GrpcMarshallers.Create<TItem>(model));
        context.AddServerStreamingMethod(method, [new MappedGrpcMethod(model, GrpcMethodSchema.From(method))],
            static (service, request, writer, call) => service.InvokeAsync(request, writer, call));
    }
}
