using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Grpc.AspNetCore.Server.Model;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Core.Building;
using Schemata.Resource.Foundation;
using Schemata.Resource.Skeleton;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Messaging.Skeleton;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Security.Skeleton;
using Schemata.Transport.Grpc;

namespace Schemata.Resource.Grpc;

/// <summary>
///     Registers AIP-136 custom method unary RPCs on a code-first gRPC
///     resource service. The RPC name follows the AIP-136 convention
///     <c>{Verb}{Singular}</c> and is exposed on the resource's existing
///     service so callers see verbs and CRUD on the same surface
///     per <seealso href="https://google.aip.dev/136">AIP-136: Custom methods</seealso>.
/// </summary>
internal static class ResourceCustomMethod
{
    private static readonly MethodInfo RegisterTypedMethod = typeof(ResourceCustomMethod)
        .GetMethod(nameof(RegisterTyped), BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>
    ///     Registers custom-method RPCs for the supplied resource service type.
    /// </summary>
    /// <typeparam name="TService">The closed resource service type.</typeparam>
    /// <param name="context">The gRPC service method discovery context.</param>
    /// <param name="config">The host's resource protobuf model.</param>
    /// <param name="registry">The registered resources.</param>
    public static void Register<TService>(
        ServiceMethodProviderContext<TService> context,
        ResourceGrpcModel                      config,
        ResourceRegistry                      registry
    ) where TService : class {
        var serviceType = typeof(TService);
        if (!serviceType.IsGenericType || serviceType.GetGenericTypeDefinition() != typeof(ResourceService<,,,>)) {
            return;
        }

        var entity  = serviceType.GetGenericArguments()[0];
        var methods = registry.GetMethods(entity);
        if (methods.Count == 0) {
            return;
        }

        if (registry.GetResource(entity) is { } resourceAttr && !GrpcResourceHelper.IsGrpcEnabled(resourceAttr)) {
            return;
        }

        var descriptor = ResourceNameDescriptor.ForType(entity);
        var service    = GrpcResourceNaming.ServiceFullName(entity, descriptor);

        foreach (var method in methods) {
            var methodDescriptor = ResourceMethodHandlerHelper.Describe(entity, method.Handler);
            if (methodDescriptor is null) {
                continue;
            }

            var rpcName = GrpcResourceNaming.CustomMethodName(descriptor, method.Verb);

            var generic = RegisterTypedMethod.MakeGenericMethod(
                typeof(TService), entity, methodDescriptor.Request, methodDescriptor.Response);
            generic.Invoke(null, [context, config, service, rpcName, method]);
        }
    }

    private static void RegisterTyped<TService, TEntity, TRequest, TResponse>(
        ServiceMethodProviderContext<TService> context,
        ResourceGrpcModel                      config,
        string                                 service,
        string                                 rpcName,
        ResourceMethodRegistration             method
    )
        where TService : class
        where TEntity : class, ICanonicalName
        where TRequest : class, IRequest<TResponse>, IRequestPrincipal
        where TResponse : class, ICanonicalName {
        var rpc = new Method<TRequest, TResponse>(
            MethodType.Unary,
            service,
            rpcName,
            GrpcMarshallers.Create<TRequest>(config.Model),
            GrpcMarshallers.Create<TResponse>(config.Model));

        // [Anonymous] operations keep their exemption at the transport boundary; the
        // service-level scheme policy short-circuits for endpoints carrying IAllowAnonymous.
        object[] metadata = AnonymousAccess.IsAnonymous(typeof(TEntity), method.Verb) ? [new AllowAnonymousAttribute()] : [];

        context.AddSchemataUnaryMethod(config.Model, rpc, metadata,
            (_, request, callContext) => InvokeAsync<TEntity, TRequest, TResponse>(request, callContext, method));
    }

    private static async Task<TResponse> InvokeAsync<TEntity, TRequest, TResponse>(
        TRequest          request,
        ServerCallContext ctx,
        ResourceMethodRegistration method
    )
        where TEntity : class, ICanonicalName
        where TRequest : class, IRequest<TResponse>, IRequestPrincipal
        where TResponse : class, ICanonicalName {
        var http       = ctx.GetHttpContext();
        var dispatcher = http.RequestServices.GetRequiredService<IRequestDispatcher>();
        var name       = method.Scope == ResourceMethodScope.Instance && request is ICanonicalName canonical
            ? canonical.CanonicalName
            : null;

        var parent = method.Scope == ResourceMethodScope.Collection ? ResourceMethodBinding.GetParent<TEntity>(request) : null;

        var response = await dispatcher.SendAsync<ResourceMethodRequest<TEntity, TRequest, TResponse>, TResponse>(
            new(method.Verb, name, request, http.User, parent), ctx.CancellationToken);
        return response ?? CreateEmptyResponse<TResponse>();
    }

    private static TResponse CreateEmptyResponse<TResponse>() where TResponse : class {
        if (typeof(TResponse).GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) is { } ctor
         && ctor.Invoke(null) is TResponse instance) {
            return instance;
        }

        if (RuntimeHelpers.GetUninitializedObject(typeof(TResponse)) is TResponse fallback) {
            return fallback;
        }

        throw new InvalidOperationException($"Unable to create empty response instance of '{typeof(TResponse).FullName}'.");
    }
}
