using Grpc.AspNetCore.Server.Model;

namespace Schemata.Quota.Grpc;

internal sealed class QuotaGrpcMethodProvider(QuotaGrpcModel model) : IServiceMethodProvider<QuotaGrpcService>
{
    public void OnServiceMethodDiscovery(ServiceMethodProviderContext<QuotaGrpcService> context) {
        context.AddUnaryMethod(model.Reserve, [],
            static (service, request, call) => service.ReserveAsync(request, new(service, call)).AsTask());
        context.AddUnaryMethod(model.Commit, [],
            static (service, request, call) => service.CommitAsync(request, new(service, call)).AsTask());
        context.AddUnaryMethod(model.Release, [],
            static (service, request, call) => service.ReleaseAsync(request, new(service, call)).AsTask());
        context.AddUnaryMethod(model.ListLedger, [],
            static (service, request, call) => service.ListLedgerAsync(request, new(service, call)).AsTask());
    }
}

