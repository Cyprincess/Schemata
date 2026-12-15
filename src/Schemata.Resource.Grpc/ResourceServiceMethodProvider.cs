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
internal sealed class ResourceServiceMethodProvider<TService>(ResourceGrpcModel model, ResourceRegistry registry)
    : IServiceMethodProvider<TService> where TService : class
{
    private static readonly Action<ServiceMethodProviderContext<TService>, ResourceGrpcModel, ResourceRegistry>? Registrar =
        ResourceServiceMethods.CreateRegistrar<TService>();

    public void OnServiceMethodDiscovery(ServiceMethodProviderContext<TService> context) {
        Registrar?.Invoke(context, model, registry);
        ResourceCustomMethod.Register(context, model, registry);
    }
}

internal static class ResourceServiceMethods
{
    private static readonly MethodInfo RegisterAllMethod =
        typeof(ResourceServiceMethods).GetMethod(nameof(RegisterAll), BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Missing standard resource RPC registration method.");

    private static readonly Marshaller<Empty> EmptyMarshaller = new((_, ctx) => ctx.Complete([]), _ => new());

    public static Action<ServiceMethodProviderContext<TService>, ResourceGrpcModel, ResourceRegistry>? CreateRegistrar<TService>()
        where TService : class {
        var type = typeof(TService);
        if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(ResourceService<,,,>)) {
            return null;
        }

        return RegisterAllMethod.MakeGenericMethod(type.GetGenericArguments())
            .CreateDelegate<Action<ServiceMethodProviderContext<TService>, ResourceGrpcModel, ResourceRegistry>>();
    }

    private static void RegisterAll<TEntity, TRequest, TDetail, TSummary>(
        ServiceMethodProviderContext<ResourceService<TEntity, TRequest, TDetail, TSummary>> context,
        ResourceGrpcModel                                                                   config,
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
            context.AddSchemataUnaryMethod(model, Unary<ListRequest, ListResultBase<TEntity, TSummary>>(Operations.List),
                Metadata(nameof(Operations.List)),
                async (svc, req, ctx) => {
                    IResourceService<TEntity, TRequest, TDetail, TSummary> resource = svc;
                    return await resource.ListAsync(req, new(svc, ctx));
                });
        }

        if (IsAllowed(Operations.Get)) {
            context.AddSchemataUnaryMethod(model, Unary<GetRequest, TDetail>(Operations.Get),
                Metadata(nameof(Operations.Get)), async (svc, req, ctx) => {
                    IResourceService<TEntity, TRequest, TDetail, TSummary> resource = svc;
                    return await resource.GetAsync(req, new(svc, ctx));
                });
        }

        // ASP.NET Core gRPC rejects null unary responses before marshalling. Deserialize
        // an empty payload through the configured model when the mutation has no detail.
        if (IsAllowed(Operations.Create)) {
            context.AddSchemataUnaryMethod(model, Unary<TRequest, TDetail>(Operations.Create),
                Metadata(nameof(Operations.Create)), async (svc, req, ctx) => {
                    IResourceService<TEntity, TRequest, TDetail, TSummary> resource = svc;
                    return await resource.CreateAsync(req, new(svc, ctx)) ?? model.Deserialize<TDetail>(ReadOnlySequence<byte>.Empty);
                });
        }

        if (IsAllowed(Operations.Update)) {
            context.AddSchemataUnaryMethod(model, Unary<TRequest, TDetail>(Operations.Update),
                Metadata(nameof(Operations.Update)), async (svc, req, ctx) => {
                    IResourceService<TEntity, TRequest, TDetail, TSummary> resource = svc;
                    return await resource.UpdateAsync(req, new(svc, ctx)) ?? model.Deserialize<TDetail>(ReadOnlySequence<byte>.Empty);
                });
        }

        if (IsAllowed(Operations.Delete)) {
            // Soft-deletable resources respond with the updated resource per AIP-164;
            // hard-deletable resources respond with Empty per AIP-135.
            if (typeof(ISoftDelete).IsAssignableFrom(typeof(TEntity))) {
                context.AddSchemataUnaryMethod(model, Unary<DeleteRequest, TDetail>(Operations.Delete),
                    Metadata(nameof(Operations.Delete)),
                    async (svc, req, ctx) => {
                        IResourceService<TEntity, TRequest, TDetail, TSummary> resource = svc;
                        return await resource.DeleteAsync(req, new(svc, ctx)) ?? model.Deserialize<TDetail>(ReadOnlySequence<byte>.Empty);
                    });
            } else {
                context.AddSchemataUnaryMethod(model, Unary<DeleteRequest, Empty>(Operations.Delete, EmptyMarshaller),
                    Metadata(nameof(Operations.Delete)),
                    async (svc, req, ctx) => {
                        IResourceService<TEntity, TRequest, TDetail, TSummary> resource = svc;
                        await resource.DeleteAsync(req, new(svc, ctx));
                        return new();
                    });
            }
        }

        return;

        Method<TInput, TOutput> Unary<TInput, TOutput>(Operations operation, Marshaller<TOutput>? response = null) =>
            new(MethodType.Unary, service, GrpcResourceNaming.MethodName(descriptor, operation),
                GrpcMarshallers.Create<TInput>(model), response ?? GrpcMarshallers.Create<TOutput>(model));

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
