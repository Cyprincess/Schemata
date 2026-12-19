#nullable enable

using System;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Core.Building;
using Schemata.Messaging.Skeleton;
using Schemata.Resource.Skeleton.Commands;

namespace Schemata.Resource.Foundation;

/// <summary>Binds the parent of a collection-scoped custom method to its request.</summary>
public static class ResourceMethodBinding
{
    internal static void SetParent<TEntity>(object request, string? parent) {
        switch (request) {
            case IChild child:
                child.Parent = parent;
                break;
            case PurgeResourceRequest<TEntity> purge:
                purge.Parent = parent;
                break;
        }
    }

    /// <summary>Reads the parent field carried by a collection-scoped request DTO.</summary>
    public static string? GetParent<TEntity>(object request) => request switch {
        IChild child => child.Parent,
        PurgeResourceRequest<TEntity> purge => purge.Parent,
        _ => null,
    };

    internal static ResourceMethodRegistration Resolve<TEntity, TRequest, TResponse>(IServiceProvider services, string verb)
        where TEntity : class, ICanonicalName
        where TRequest : IRequest<TResponse> {
        foreach (var method in services.GetRequiredService<ResourceRegistry>().GetMethods(typeof(TEntity))) {
            if (method.Verb == verb && typeof(IRequestHandler<TRequest, TResponse>).IsAssignableFrom(method.Handler)) {
                return method;
            }
        }

        throw new InvalidOperationException(
            $"Custom method '{verb}' is not registered for resource '{typeof(TEntity).FullName}' and request '{typeof(TRequest).FullName}'.");
    }
}
