using Grpc.AspNetCore.Server.Model;
using Schemata.Transport.Grpc;

namespace Schemata.Insight.Grpc;

/// <summary>
///     Binds the single unary Insight query method onto the gRPC service at discovery time, using the
///     shared <see cref="InsightGrpcMethods.Query" /> definition.
/// </summary>
internal sealed class InsightServiceMethodProvider : IServiceMethodProvider<InsightGrpcService>
{
    #region IServiceMethodProvider<InsightGrpcService> Members

    void IServiceMethodProvider<InsightGrpcService>.OnServiceMethodDiscovery(
        ServiceMethodProviderContext<InsightGrpcService> context
    ) {
        context.AddSchemataUnaryMethod(InsightGrpcMethods.Model, InsightGrpcMethods.Query, [],
            static (service, request, call) => service.QueryAsync(request, new(service, call)).AsTask());
    }

    #endregion
}
