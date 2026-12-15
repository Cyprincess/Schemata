using System;
using System.Buffers;
using System.Reflection;
using Grpc.AspNetCore.Server.Model;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Core.Building;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Security.Skeleton;
using Schemata.Transport.Grpc;
using Empty = Google.Protobuf.WellKnownTypes.Empty;

namespace Schemata.Resource.Grpc;

/// <summary>
///     Adds standard resource RPC methods to generated gRPC services.
/// </summary>
/// <typeparam name="TService">The service type being discovered by ASP.NET Core gRPC.</typeparam>
internal sealed class ResourceServiceMethodProvider<TService> : IServiceMethodProvider<TService>
    where TService : class
{
    private static readonly Action<ServiceMethodProviderContext<TService>, ResourceBinderConfiguration, ResourceRegistry>? Registrar =
        ResourceServiceMethods.CreateRegistrar<TService>();

    private readonly ResourceBinderConfiguration _config;
    private readonly ResourceRegistry           _registry;

    /// <summary>
    ///     Initializes a method provider for resource gRPC services.
    /// </summary>
    /// <param name="config">The resource gRPC binder configuration.</param>
    /// <param name="registry">The registered resources.</param>
    public ResourceServiceMethodProvider(
        ResourceBinderConfiguration config,
        ResourceRegistry           registry
    ) {
        _config   = config;
        _registry = registry;
    }

    #region IServiceMethodProvider<TService> Members

    void IServiceMethodProvider<TService>.OnServiceMethodDiscovery(ServiceMethodProviderContext<TService> context) {
        Registrar?.Invoke(context, _config, _registry);
        ResourceCustomMethod.Register(context, _config, _registry);
    }

    #endregion
}

internal static class ResourceServiceMethods
{
    private static readonly MethodInfo RegisterAllMethod =
        typeof(ResourceServiceMethods).GetMethod(nameof(RegisterAll), BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Missing standard resource RPC registration method.");

    private static readonly Marshaller<Empty> EmptyMarshaller = new((_, ctx) => ctx.Complete([]), _ => new());

    public static Action<ServiceMethodProviderContext<TService>, ResourceBinderConfiguration, ResourceRegistry>? CreateRegistrar<TService>()
        where TService : class {
        var type = typeof(TService);
        if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(ResourceService<,,,>)) {
            return null;
        }

        return RegisterAllMethod.MakeGenericMethod(type.GetGenericArguments())
            .CreateDelegate<Action<ServiceMethodProviderContext<TService>, ResourceBinderConfiguration, ResourceRegistry>>();
    }

    private static void RegisterAll<TEntity, TRequest, TDetail, TSummary>(
        ServiceMethodProviderContext<ResourceService<TEntity, TRequest, TDetail, TSummary>> context,
        ResourceBinderConfiguration                                                         config,
        ResourceRegistry                                                                    registry
    )
        where TEntity : class, ICanonicalName
        where TRequest : class, ICanonicalName
        where TDetail : class, ICanonicalName
        where TSummary : class, ICanonicalName {
        var model      = config.Model;
        var descriptor = ResourceNameDescriptor.ForType<TEntity>();
        var service    = GrpcResourceNaming.ServiceFullName(typeof(TEntity), descriptor);

        var allowed = registry.GetResource(typeof(TEntity))?.Operations;

        if (IsAllowed(Operations.List)) {
            context.AddUnaryMethod(
                config.Record(new Method<ListRequest, ListResultBase<TEntity, TSummary>>(MethodType.Unary, service, GrpcResourceNaming.MethodName(descriptor, Operations.List), GrpcMarshallers.Create<ListRequest>(model), GrpcMarshallers.Create<ListResultBase<TEntity, TSummary>>(model))), Metadata(nameof(Operations.List)),
                async (svc, req, ctx) => {
                    IResourceService<TEntity, TRequest, TDetail, TSummary> resource = svc;
                    return await resource.ListAsync(req, new(svc, ctx));
                });
        }

        if (IsAllowed(Operations.Get)) {
            context.AddUnaryMethod(
                config.Record(new Method<GetRequest, TDetail>(MethodType.Unary, service, GrpcResourceNaming.MethodName(descriptor, Operations.Get), GrpcMarshallers.Create<GetRequest>(model), GrpcMarshallers.Create<TDetail>(model))),
                Metadata(nameof(Operations.Get)), async (svc, req, ctx) => {
                    IResourceService<TEntity, TRequest, TDetail, TSummary> resource = svc;
                    return await resource.GetAsync(req, new(svc, ctx));
                });
        }

        // ASP.NET Core gRPC rejects null unary responses before marshalling. Deserialize
        // an empty payload through the configured model when the mutation has no detail.
        if (IsAllowed(Operations.Create)) {
            context.AddUnaryMethod(
                config.Record(new Method<TRequest, TDetail>(MethodType.Unary, service, GrpcResourceNaming.MethodName(descriptor, Operations.Create), GrpcMarshallers.Create<TRequest>(model), GrpcMarshallers.Create<TDetail>(model))),
                Metadata(nameof(Operations.Create)), async (svc, req, ctx) => {
                    IResourceService<TEntity, TRequest, TDetail, TSummary> resource = svc;
                    return await resource.CreateAsync(req, new(svc, ctx)) ?? model.Deserialize<TDetail>(ReadOnlySequence<byte>.Empty);
                });
        }

        if (IsAllowed(Operations.Update)) {
            context.AddUnaryMethod(
                config.Record(new Method<TRequest, TDetail>(MethodType.Unary, service, GrpcResourceNaming.MethodName(descriptor, Operations.Update), GrpcMarshallers.Create<TRequest>(model), GrpcMarshallers.Create<TDetail>(model))),
                Metadata(nameof(Operations.Update)), async (svc, req, ctx) => {
                    IResourceService<TEntity, TRequest, TDetail, TSummary> resource = svc;
                    return await resource.UpdateAsync(req, new(svc, ctx)) ?? model.Deserialize<TDetail>(ReadOnlySequence<byte>.Empty);
                });
        }

        if (IsAllowed(Operations.Delete)) {
            // Soft-deletable resources respond with the updated resource per AIP-164;
            // hard-deletable resources respond with Empty per AIP-135.
            if (typeof(ISoftDelete).IsAssignableFrom(typeof(TEntity))) {
                context.AddUnaryMethod(
                    config.Record(new Method<DeleteRequest, TDetail>(MethodType.Unary, service, GrpcResourceNaming.MethodName(descriptor, Operations.Delete), GrpcMarshallers.Create<DeleteRequest>(model), GrpcMarshallers.Create<TDetail>(model))), Metadata(nameof(Operations.Delete)),
                    async (svc, req, ctx) => {
                        IResourceService<TEntity, TRequest, TDetail, TSummary> resource = svc;
                        return await resource.DeleteAsync(req, new(svc, ctx)) ?? model.Deserialize<TDetail>(ReadOnlySequence<byte>.Empty);
                    });
            } else {
                context.AddUnaryMethod(
                    config.Record(new Method<DeleteRequest, Empty>(MethodType.Unary, service, GrpcResourceNaming.MethodName(descriptor, Operations.Delete), GrpcMarshallers.Create<DeleteRequest>(model), EmptyMarshaller)), Metadata(nameof(Operations.Delete)),
                    async (svc, req, ctx) => {
                        IResourceService<TEntity, TRequest, TDetail, TSummary> resource = svc;
                        await resource.DeleteAsync(req, new(svc, ctx));
                        return new();
                    });
            }
        }

        return;

        object[] Metadata(string operation) {
            // [Anonymous] operations keep their exemption at the transport boundary; the
            // service-level scheme policy short-circuits for endpoints carrying IAllowAnonymous.
            return AnonymousAccess.IsAnonymous(typeof(TEntity), operation) ? [new AllowAnonymousAttribute()] : [];
        }

        bool IsAllowed(Operations verb) {
            if (allowed is null) return true;
            for (var i = 0; i < allowed.Count; i++) {
                if (allowed[i] == verb) return true;
            }
            return false;
        }
    }
}
