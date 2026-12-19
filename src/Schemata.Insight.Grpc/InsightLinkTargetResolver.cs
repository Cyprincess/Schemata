using System.Collections.Generic;
using Schemata.Core.Linking;
using Schemata.Insight.Skeleton;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Transport.Grpc.Linking;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Insight.Grpc;

public sealed class InsightLinkTargetResolver : IGrpcLinkTargetResolver
{
    public GrpcLinkTarget? Resolve(SemanticTarget target) => target is DomainOperationTarget operation
        && operation.Operation == InsightConstants.Operations.Insight
        ? new(InsightGrpcMethods.Query.FullName, operation.Parameters ?? new Dictionary<string, string?>()) : null;

    public SemanticTarget? GetTarget(string method, object request, object? result) {
        if (method != InsightGrpcMethods.Query.FullName || request is not QueryInsightRequest query) return null;
        return new DomainOperationTarget(InsightConstants.Operations.Insight, query.PageToken is { Length: > 0 } token
            ? new Dictionary<string, string?> { [Pagination.PageToken] = token }
            : null);
    }
}
