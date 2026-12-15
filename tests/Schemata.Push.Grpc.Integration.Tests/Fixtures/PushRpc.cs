using System;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;

namespace Schemata.Push.Grpc.Integration.Tests.Fixtures;

internal sealed class PushRpc : IDisposable
{
    private readonly GrpcChannel _channel;
    private readonly CallInvoker _invoker;
    private readonly PushGrpcModel _model;

    public PushRpc(GrpcChannel channel, PushGrpcModel model) {
        _channel = channel;
        _invoker = channel.CreateCallInvoker();
        _model = model;
    }

    public Task<PushSubscriptionView> CreateAsync(CreatePushSubscriptionCommand request, CallOptions options = default) =>
        CallAsync(_model.Create, request, options);

    public Task<ListPushSubscriptionsResult> ListAsync(ListPushSubscriptionsQuery request, CallOptions options = default) =>
        CallAsync(_model.List, request, options);

    public Task<DeletePushSubscriptionResult> DeleteAsync(DeletePushSubscriptionCommand request, CallOptions options = default) =>
        CallAsync(_model.Delete, request, options);

    public Task<SendPushResult> SendAsync(SendPushCommand request, CallOptions options = default) =>
        CallAsync(_model.Send, request, options);

    public void Dispose() => _channel.Dispose();

    private async Task<TResponse> CallAsync<TRequest, TResponse>(
        Method<TRequest, TResponse> method, TRequest request, CallOptions options
    ) where TRequest : class where TResponse : class {
        using var call = _invoker.AsyncUnaryCall(method, null, options, request);
        return await call.ResponseAsync;
    }
}
