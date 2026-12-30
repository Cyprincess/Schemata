using ProtoBuf;
using Grpc.Core;
using ProtoBuf.Meta;
using Schemata.Insight.Grpc.Wire;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Transport.Grpc;
using Schemata.Transport.Grpc.Proto;

namespace Schemata.Insight.Grpc;

/// <summary>
///     The Insight query method and the protobuf model used for marshalling and reflection.
/// </summary>
public static class InsightGrpcMethods
{
    /// <summary>The fully qualified gRPC service name.</summary>
    public const string ServiceName = "schemata.insight.v1.InsightService";

    public static RuntimeTypeModel Model { get; } = CreateModel();

    private static RuntimeTypeModel CreateModel() {
        var model = RuntimeTypeModel.Create();
        model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(QueryInsightRequest));
        model.Add(typeof(QueryInsightGrpcResponse), true);
        return model;
    }

    /// <summary>The unary query method.</summary>
    public static readonly Method<QueryInsightRequest, QueryInsightGrpcResponse> Query = new(
        MethodType.Unary,
        ServiceName,
        "Query",
        GrpcMarshallers.Create<QueryInsightRequest>(Model),
        GrpcMarshallers.Create<QueryInsightGrpcResponse>(Model));
}
