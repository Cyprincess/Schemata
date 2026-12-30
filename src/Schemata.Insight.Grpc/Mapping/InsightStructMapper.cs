using Schemata.Transport.Grpc;
using Schemata.Transport.Grpc.Wire;
using Schemata.Insight.Grpc.Wire;
using Schemata.Insight.Skeleton.Models;

namespace Schemata.Insight.Grpc.Mapping;

/// <summary>Encodes dynamic rows and their schema using the shared gRPC value types.</summary>
public static class InsightStructMapper
{
    public static QueryInsightGrpcResponse ToResponse(QueryInsightResponse response) {
        var message = new QueryInsightGrpcResponse {
            NextPageToken = response.NextPageToken,
            TotalSize     = response.TotalSize,
        };

        foreach (var row in response.Rows) {
            message.Rows.Add(DynamicValueMapper.ToStruct(InsightValueModel.EncodeRow(row, response.Schema), InsightValueModel.Unsupported));
        }

        foreach (var field in response.Schema) {
            message.Schema.Add(ToFieldDescriptor(field));
        }

        foreach (var unreachable in response.Unreachable) {
            message.Unreachable.Add(unreachable);
        }

        return message;
    }

    private static DynamicFieldDescriptor<FieldType> ToFieldDescriptor(FieldDescriptor field) {
        var message = new DynamicFieldDescriptor<FieldType> {
            Name        = field.Name,
            Type        = field.Type,
            SourceAlias = field.SourceAlias,
            IsList      = field.IsList,
            Element     = field.Element is null ? null : ToFieldDescriptor(field.Element),
        };

        foreach (var child in field.Children) {
            message.Children.Add(ToFieldDescriptor(child));
        }

        return message;
    }
}
