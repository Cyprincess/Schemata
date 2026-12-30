using Grpc.AspNetCore.Server.Model;
using Schemata.Transport.Grpc;

namespace Schemata.Push.Grpc;

/// <summary>
///     Registers the Push control-plane unary methods on the shared model.
/// </summary>
internal sealed class PushControlMethodProvider(PushGrpcModel model) : IServiceMethodProvider<PushControlGrpcService>
{
    #region IServiceMethodProvider<PushControlGrpcService> Members

    public void OnServiceMethodDiscovery(ServiceMethodProviderContext<PushControlGrpcService> context) {
        context.AddSchemataUnaryMethod(model.Model, model.Create, [],
            static (service, request, call) => service.CreateAsync(request, new(service, call)).AsTask());

        context.AddSchemataUnaryMethod(model.Model, model.List, [],
            static (service, request, call) => service.ListAsync(request, new(service, call)).AsTask());

        context.AddSchemataUnaryMethod(model.Model, model.Delete, [],
            static (service, request, call) => service.DeleteAsync(request, new(service, call)).AsTask());

        context.AddSchemataUnaryMethod(model.Model, model.Pause, [],
            static (service, request, call) => service.PauseAsync(request, new(service, call)).AsTask());

        context.AddSchemataUnaryMethod(model.Model, model.Resume, [],
            static (service, request, call) => service.ResumeAsync(request, new(service, call)).AsTask());

        context.AddSchemataUnaryMethod(model.Model, model.Rotate, [],
            static (service, request, call) => service.RotateAsync(request, new(service, call)).AsTask());

        context.AddSchemataUnaryMethod(model.Model, model.Rebind, [],
            static (service, request, call) => service.RebindAsync(request, new(service, call)).AsTask());

        context.AddSchemataUnaryMethod(model.Model, model.JoinChannel, [],
            static (service, request, call) => service.JoinChannelAsync(request, new(service, call)).AsTask());

        context.AddSchemataUnaryMethod(model.Model, model.LeaveChannel, [],
            static (service, request, call) => service.LeaveChannelAsync(request, new(service, call)).AsTask());

        context.AddSchemataUnaryMethod(model.Model, model.SubscribeTopic, [],
            static (service, request, call) => service.SubscribeTopicAsync(request, new(service, call)).AsTask());

        context.AddSchemataUnaryMethod(model.Model, model.UnsubscribeTopic, [],
            static (service, request, call) => service.UnsubscribeTopicAsync(request, new(service, call)).AsTask());

        context.AddSchemataUnaryMethod(model.Model, model.Send, [],
            static (service, request, call) => service.SendAsync(request, new(service, call)).AsTask());
    }

    #endregion
}

