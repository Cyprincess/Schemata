using Grpc.AspNetCore.Server.Model;
using Schemata.Transport.Grpc;

namespace Schemata.Quota.Grpc;

internal sealed class QuotaGrpcMethodProvider(QuotaGrpcModel model) : IServiceMethodProvider<QuotaGrpcService>
{
    public void OnServiceMethodDiscovery(ServiceMethodProviderContext<QuotaGrpcService> context) {
        context.AddSchemataUnaryMethod(model.Model, model.Reserve, [],
            static (service, request, call) => service.ReserveAsync(request, new(service, call)).AsTask());
        context.AddSchemataUnaryMethod(model.Model, model.Commit, [],
            static (service, request, call) => service.CommitAsync(request, new(service, call)).AsTask());
        context.AddSchemataUnaryMethod(model.Model, model.Release, [],
            static (service, request, call) => service.ReleaseAsync(request, new(service, call)).AsTask());
        context.AddSchemataUnaryMethod(model.Model, model.ListLedger, [],
            static (service, request, call) => service.ListLedgerAsync(request, new(service, call)).AsTask());
    }
}

