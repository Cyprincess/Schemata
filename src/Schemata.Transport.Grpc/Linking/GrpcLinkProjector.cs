using System;
using System.Collections.Generic;
using System.Linq;
using Schemata.Abstractions.Linking;
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;
using Schemata.Core.Linking;
using Schemata.Common.Linking;

namespace Schemata.Transport.Grpc.Linking;

public sealed class GrpcLinkProjector(IEnumerable<IGrpcLinkTargetResolver> resolvers)
{
    public LinkContext CreateContext(string method, object request, object? result, ResourceRegistration? resource) {
        var target = resolvers.Select(resolver => resolver.GetTarget(method, request, result)).FirstOrDefault(value => value is not null);
        return new(target, result, resource, request as ILinkRequest ?? (request is ListRequest list ? new ListInput(list) : null));
    }

    public WebLink? Project(SemanticLink link, LinkContext context) {
        var target = resolvers.Select(resolver => resolver.Resolve(link.Target)).FirstOrDefault(value => value is not null);
        if (target is null) return null;
        if (link.Title is { } title && title.AsSpan().IndexOfAnyExceptInRange(' ', '~') >= 0) return null;

        Dictionary<string, string>? inputs = null;
        foreach (var (key, value) in target.Inputs) {
            if (value is null) continue;
            if (value.AsSpan().IndexOfAnyExceptInRange(' ', '~') >= 0) return null;
            (inputs ??= new()).Add(key, value);
        }
        var projected = new WebLink(target.Method, link.Relation, Title: link.Title, Extensions: inputs);
        return LinkValue.IsRepresentable(projected) ? projected : null;
    }

    private sealed class ListInput(ListRequest request) : ILinkRequest
    {
        public string? GetInput(string name) => name switch {
            "page_token" => request.PageToken,
            "parent" => request.Parent,
            "filter" => request.Filter,
            _ => null,
        };
    }
}
