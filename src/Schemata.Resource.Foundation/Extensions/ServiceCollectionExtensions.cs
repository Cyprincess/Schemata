using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Core.Linking;
using Schemata.Resource.Foundation.Linking;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Resource.Skeleton;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Resource.Foundation;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Resource.Foundation.Handlers;
using Schemata.Scheduling.Skeleton;
using static Schemata.Abstractions.SchemataConstants;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
///     Extension methods registering the AIP resource pipeline and individual resources.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    ///     Registers the resource operation handlers and the advisor pipeline shared by every resource.
    ///     Individual resources are registered separately, through <see cref="SchemataResourceBuilder" />.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSchemataResources(this IServiceCollection services) {
        return AddSchemataResources(services, includeFreshness: true);
    }

    private static IServiceCollection AddSchemataResources(this IServiceCollection services, bool includeFreshness) {
        ResourceLocalization.EnsureRegistered();
        services.AddDispatch();

        services.TryAddScoped(typeof(ResourceOperationHandler<,,,>));
        services.TryAddScoped(typeof(ResourceMethodOperationHandler<,,>));

        services.AddHttpContextAccessor();
        services.AddDataProtection();
        services.TryAddScoped<IResourceLinkPolicy, ResourceLinkPolicy>();
        services.TryAddScoped<ResourceLinkSemantics>();

        services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IResourceUpdateAdvisor<,,>), typeof(AdviceApplyChildParent<,,>)));
        services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IResourceUpdateAdvisor<,,>), typeof(AdviceUpdateSoftDeleted<,,>)));

        if (includeFreshness) {
            services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IResourceUpdateAdvisor<,,>), typeof(AdviceUpdateFreshness<,,>)));
            services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IResourceDeleteAdvisor<,>), typeof(AdviceDeleteFreshness<,>)));

            // The response ETag source for detail responses; overriding it swaps the weak-timestamp tag
            // for a domain-specific one.
            services.TryAddSingleton<IEntityTagProvider, DefaultEntityTagProvider>();
        }

        // The built-in AIP-165 purge runs as the restart-durable PurgeJob<TEntity>. One open-generic
        // registration resolves the job for any soft-deletable entity, and one resolver maps the
        // stable purge:{collection} key back to its closed-generic type so a reloaded purge operation
        // rebuilds after a restart.
        services.TryAddTransient(typeof(PurgeJob<>));
        services.TryAddSingleton<IResourceTypeResolver, DefaultResourceTypeResolver>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IScheduledJobKeyResolver, PurgeJobKeyResolver>());

        return services;
    }

    /// <summary>
    ///     Registers the shared resource pipeline over the registry carried by <paramref name="schemata" />
    ///     and emits all declared resources, custom methods, stage advisors, and security wraps.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="schemata">The Schemata options carrying the shared resource registry.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSchemataResources(this IServiceCollection services, SchemataOptions schemata) {
        var registry = ResourceRegistry.GetOrAdd(schemata, services);
        AddSchemataResources(services, registry.Stages.IsEnabled(ResourcePipelineStage.Freshness));
        registry.Emit(services, CreateWiring());
        return services;
    }

    private static ResourcePipelineWiring CreateWiring() => new(
        PrepareMethods,
        InstallResource,
        InstallMethod,
        ResourceAuthorizationRegistration.RegisterAuthentication,
        ResourceAuthorizationRegistration.RegisterAuthorization
    );

    internal static IServiceCollection AddResource(this IServiceCollection services, ResourceAttribute resource, ResourceRegistry registry) {
        AddSchemataResources(services, registry.Stages.IsEnabled(ResourcePipelineStage.Freshness));
        var methods = resource.Entity.GetCustomAttributes<ResourceMethodAttribute>().ToList();
        if (resource.Methods is not null) methods.AddRange(resource.Methods);
        registry.EmitResource(services, resource, methods, CreateWiring());
        return services;
    }

    private static void InstallResource(IServiceCollection services, ResourceRegistration resource, ResourcePipelineStageOptions stages) {
        AddResourceExecutionCore(services, resource);

        var entity  = resource.Entity;
        var request = resource.Request;
        var detail  = resource.Detail;
        var summary = resource.Summary;

        var createRequest  = typeof(CreateResourceRequest<,,>).MakeGenericType(entity, request, detail);
        var createResponse = typeof(CreateResultBase<>).MakeGenericType(detail);
        var updateRequest  = typeof(UpdateResourceRequest<,,>).MakeGenericType(entity, request, detail);
        var updateResponse = typeof(UpdateResultBase<>).MakeGenericType(detail);

        services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IRequestPipelineAdvisor<,>).MakeGenericType(createRequest, createResponse), typeof(ResourceCreateSanitizePipelineAdvisor<,,>).MakeGenericType(entity, request, detail)));
        if (stages.IsEnabled(ResourcePipelineStage.CreateValidation)) {
            services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IRequestPipelineAdvisor<,>).MakeGenericType(createRequest, createResponse), typeof(ResourceCreateValidationPipelineAdvisor<,,>).MakeGenericType(entity, request, detail)));
        }
        services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IRequestPipelineAdvisor<,>).MakeGenericType(updateRequest, updateResponse), typeof(ResourceUpdateSanitizePipelineAdvisor<,,>).MakeGenericType(entity, request, detail)));
        if (stages.IsEnabled(ResourcePipelineStage.UpdateValidation)) {
            services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IRequestPipelineAdvisor<,>).MakeGenericType(updateRequest, updateResponse), typeof(ResourceUpdateValidationPipelineAdvisor<,,>).MakeGenericType(entity, request, detail)));
        }

        var listRequest  = typeof(ListResourceQueryRequest<,>).MakeGenericType(entity, summary);
        var listResponse = typeof(ListResultBase<,>).MakeGenericType(entity, summary);
        services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IRequestPipelineAdvisor<,>).MakeGenericType(listRequest, listResponse), typeof(ResourceListResponsePipelineAdvisor<,>).MakeGenericType(entity, summary)));
        var getRequest  = typeof(GetResourceQueryRequest<,>).MakeGenericType(entity, detail);
        var getResponse = typeof(GetResultBase<>).MakeGenericType(detail);
        services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IRequestPipelineAdvisor<,>).MakeGenericType(getRequest, getResponse), typeof(ResourceGetResponsePipelineAdvisor<,>).MakeGenericType(entity, detail)));
        services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IRequestPipelineAdvisor<,>).MakeGenericType(createRequest, createResponse), typeof(ResourceCreateResponsePipelineAdvisor<,,>).MakeGenericType(entity, request, detail)));
        services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IRequestPipelineAdvisor<,>).MakeGenericType(updateRequest, updateResponse), typeof(ResourceUpdateResponsePipelineAdvisor<,,>).MakeGenericType(entity, request, detail)));

        if (stages.IsEnabled(ResourcePipelineStage.CreateIdempotency)) {
            services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IRequestPipelineAdvisor<,>).MakeGenericType(createRequest, createResponse), typeof(ResourceCreateIdempotencyPipelineAdvisor<,,>).MakeGenericType(entity, request, detail)));
        }
        if (stages.IsEnabled(ResourcePipelineStage.UpdateIdempotency)) {
            services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IRequestPipelineAdvisor<,>).MakeGenericType(updateRequest, updateResponse), typeof(ResourceUpdateIdempotencyPipelineAdvisor<,,>).MakeGenericType(entity, request, detail)));
        }
        var deleteRequest  = typeof(DeleteResourceRequest<,>).MakeGenericType(entity, detail);
        var deleteResponse = typeof(DeleteResultBase<>).MakeGenericType(detail);
        services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IRequestPipelineAdvisor<,>).MakeGenericType(deleteRequest, deleteResponse), typeof(ResourceDeleteResponsePipelineAdvisor<,>).MakeGenericType(entity, detail)));

        var collection = ResourceNameDescriptor.ForType(entity).CollectionPath;
        if (!string.IsNullOrWhiteSpace(collection)) {
            RegisterStandardContract(services, resource.Operations, Operations.Get, getRequest, getResponse,
                typeof(GetResourceQueryRequestCodec<,>).MakeGenericType(entity, detail),
                $"resource.v1.{collection}.get");
            RegisterStandardContract(services, resource.Operations, Operations.List, listRequest, listResponse,
                typeof(ListResourceQueryRequestCodec<,>).MakeGenericType(entity, summary),
                $"resource.v1.{collection}.list");
            RegisterStandardContract(services, resource.Operations, Operations.Create, createRequest, createResponse,
                typeof(CreateResourceRequestCodec<,,>).MakeGenericType(entity, request, detail),
                $"resource.v1.{collection}.create");
            RegisterStandardContract(services, resource.Operations, Operations.Update, updateRequest, updateResponse,
                typeof(UpdateResourceRequestCodec<,,>).MakeGenericType(entity, request, detail),
                $"resource.v1.{collection}.update");
            RegisterStandardContract(services, resource.Operations, Operations.Delete, deleteRequest, deleteResponse,
                typeof(DeleteResourceRequestCodec<,>).MakeGenericType(entity, detail),
                $"resource.v1.{collection}.delete");
        }
    }

    private static void RegisterStandardContract(
        IServiceCollection         services,
        IReadOnlyList<Operations>? allowed,
        Operations                 operation,
        Type                       request,
        Type                       response,
        Type                       codec,
        string                     name
    ) {
        if (allowed is not null && !allowed.Contains(operation)) {
            return;
        }

        services.AddRequestContract(request, response, name);
        services.TryAddScoped(typeof(IRequestCodec<,>).MakeGenericType(request, response), codec);
    }

    /// <summary>
    ///     Registers the standard operation handlers and the handler, envelope dispatcher and operation
    ///     handler for each custom method of one resource. The host owns public request dispatch and
    ///     the shared pipeline advisors.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="resource">The prepared resource registration.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddResourceExecution(this IServiceCollection services, ResourceRegistration resource) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(resource);

        AddResourceExecutionCore(services, resource);

        foreach (var method in resource.Methods) {
            if (ResourceMethodHandlerHelper.Describe(entity: resource.Entity, method.Handler) is not { } descriptor) {
                throw new InvalidOperationException(
                    $"Handler '{method.Handler.FullName}' for verb '{method.Verb}' on resource "
                    + $"'{resource.Entity.FullName}' must implement IRequestHandler<TRequest, TResponse>, "
                    + "where TRequest implements IRequest<TResponse> and IRequestPrincipal.");
            }

            AddMethodExecution(services, resource.Entity, method, descriptor);
        }

        return services;
    }

    private static void AddResourceExecutionCore(IServiceCollection services, ResourceRegistration resource) {
        var entity  = resource.Entity;
        var request = resource.Request;
        var detail  = resource.Detail;
        var summary = resource.Summary;

        services.TryAddScoped<IResourceLinkPolicy, ResourceLinkPolicy>();
        services.TryAddScoped<ResourceLinkSemantics>();

        AddStandardHandlers(services, entity, request, detail, summary);
        services.TryAddScoped(typeof(ResourceOperationHandler<,,,>).MakeGenericType(entity, request, detail, summary));
    }

    private static void AddMethodExecution(
        IServiceCollection              services,
        Type                            entity,
        ResourceMethodRegistration      method,
        ResourceMethodHandlerDescriptor descriptor
    ) {
        var handlerInterface = typeof(IRequestHandler<,>).MakeGenericType(descriptor.Request, descriptor.Response);
        var envelope         = typeof(ResourceMethodRequest<,,>).MakeGenericType(entity, descriptor.Request, descriptor.Response);
        services.TryAddKeyedScoped(handlerInterface, (entity, method.Verb), method.Handler);
        AddHandler(services, typeof(IRequestHandler<,>).MakeGenericType(envelope, descriptor.Response),
            typeof(ResourceMethodDispatchHandler<,,>).MakeGenericType(entity, descriptor.Request, descriptor.Response));
        var operationHandler = typeof(ResourceMethodOperationHandler<,,>).MakeGenericType(entity, descriptor.Request, descriptor.Response);
        services.TryAdd(ServiceDescriptor.Scoped(operationHandler, operationHandler));
    }

    private static IReadOnlyList<ResourceMethodRegistration> PrepareMethods(ResourceRegistration resource) {
        EnsureAddressablePattern(resource.Entity);
        var methods = resource.Methods.ToList();
        AddBuiltInMethods(resource, methods, resource.Entity, resource.Detail);
        foreach (var method in methods) {
            if (ResourceMethodHandlerHelper.Describe(resource.Entity, method.Handler) is null) {
                throw new InvalidOperationException(
                    $"Handler '{method.Handler.FullName}' for verb '{method.Verb}' on resource "
                    + $"'{resource.Entity.FullName}' must implement IRequestHandler<TRequest, TResponse>, "
                    + "where TRequest implements IRequest<TResponse> and IRequestPrincipal.");
            }
        }
        return methods;
    }

    private static void InstallMethod(
        IServiceCollection           services,
        ResourceRegistration         resource,
        ResourceMethodRegistration   method,
        ResourcePipelineStageOptions stages
    ) {
        var entity     = resource.Entity;
        var descriptor = ResourceMethodHandlerHelper.Describe(entity, method.Handler)
                      ?? throw new InvalidOperationException($"Invalid resource method handler '{method.Handler.FullName}'.");
        AddMethodExecution(services, entity, method, descriptor);

        var methodRequest  = descriptor.Request;
        var methodResponse = descriptor.Response;
        var envelope       = typeof(ResourceMethodRequest<,,>).MakeGenericType(entity, methodRequest, methodResponse);

        services.TryAddEnumerable(ServiceDescriptor.Scoped(
            typeof(IRequestPipelineAdvisor<,>).MakeGenericType(envelope, methodResponse),
            typeof(ResourceMethodResponsePipelineAdvisor<,,>).MakeGenericType(entity, methodRequest, methodResponse)));

        if (typeof(ICanonicalName).IsAssignableFrom(methodRequest)) {
            if (stages.IsEnabled(ResourcePipelineStage.MethodIdempotency)) {
                services.TryAddEnumerable(ServiceDescriptor.Scoped(
                    typeof(IRequestPipelineAdvisor<,>).MakeGenericType(envelope, methodResponse),
                    typeof(ResourceMethodIdempotencyPipelineAdvisor<,,>).MakeGenericType(entity, methodRequest, methodResponse)));
            }
            if (stages.IsEnabled(ResourcePipelineStage.Freshness)) {
                services.TryAddEnumerable(ServiceDescriptor.Scoped(
                    typeof(IResourceMethodAdvisor<,,>).MakeGenericType(entity, methodRequest, methodResponse),
                    typeof(AdviceMethodFreshness<,,>).MakeGenericType(entity, methodRequest, methodResponse)));
            }
        }

        var collection = ResourceNameDescriptor.ForType(entity).CollectionPath;
        if (!string.IsNullOrWhiteSpace(collection)) {
            var closureVerbs = resource.Methods
                .Where(candidate => ResourceMethodHandlerHelper.Describe(entity, candidate.Handler) is { } current
                                 && current.Request == methodRequest
                                 && current.Response == methodResponse)
                .Select(candidate => candidate.Verb)
                .Order(StringComparer.Ordinal);
            var role = string.Join('+', closureVerbs);

            services.AddRequestContract(envelope, methodResponse, $"resource.v1.{collection}.method.{role}");
            AddHandler(services, typeof(IRequestCodec<,>).MakeGenericType(envelope, methodResponse),
                typeof(ResourceMethodRequestCodec<,,>).MakeGenericType(entity, methodRequest, methodResponse));
        }
    }

    /// <summary>
    ///     Rejects a resource whose <see cref="CanonicalNameAttribute" /> pattern cannot address a
    ///     single row; canonical patterns must identify individual resource rows before registration.
    /// </summary>
    private static void EnsureAddressablePattern(Type entity) {
        if (!typeof(ICanonicalName).IsAssignableFrom(entity)) {
            return;
        }

        var descriptor = ResourceNameDescriptor.ForType(entity);
        if (descriptor.IsAddressable) {
            return;
        }

        var found = descriptor.Pattern is null ? "no [CanonicalName]" : $"\"{descriptor.Pattern}\"";
        throw new InvalidOperationException(
            $"Resource '{entity.FullName}' must declare a [CanonicalName] pattern ending in a placeholder "
            + $"preceded by a collection literal, such as \"books/{{book}}\". Found {found}.");
    }

    private static void AddStandardHandlers(
        IServiceCollection services,
        Type               entity,
        Type               request,
        Type               detail,
        Type               summary
    ) {
        AddHandler(
            services,
            typeof(IRequestHandler<,>).MakeGenericType(
                typeof(CreateResourceRequest<,,>).MakeGenericType(entity, request, detail),
                typeof(CreateResultBase<>).MakeGenericType(detail)),
            typeof(DefaultCreateResourceHandler<,,,>).MakeGenericType(entity, request, detail, summary));
        AddHandler(
            services,
            typeof(IRequestHandler<,>).MakeGenericType(
                typeof(GetResourceQueryRequest<,>).MakeGenericType(entity, detail),
                typeof(GetResultBase<>).MakeGenericType(detail)),
            typeof(DefaultGetResourceHandler<,,,>).MakeGenericType(entity, request, detail, summary));
        AddHandler(
            services,
            typeof(IRequestHandler<,>).MakeGenericType(
                typeof(ListResourceQueryRequest<,>).MakeGenericType(entity, summary),
                typeof(ListResultBase<,>).MakeGenericType(entity, summary)),
            typeof(DefaultListResourceHandler<,,,>).MakeGenericType(entity, request, detail, summary));
        AddHandler(
            services,
            typeof(IRequestHandler<,>).MakeGenericType(
                typeof(UpdateResourceRequest<,,>).MakeGenericType(entity, request, detail),
                typeof(UpdateResultBase<>).MakeGenericType(detail)),
            typeof(DefaultUpdateResourceHandler<,,,>).MakeGenericType(entity, request, detail, summary));
        AddHandler(
            services,
            typeof(IRequestHandler<,>).MakeGenericType(
                typeof(DeleteResourceRequest<,>).MakeGenericType(entity, detail),
                typeof(DeleteResultBase<>).MakeGenericType(detail)),
            typeof(DefaultDeleteResourceHandler<,,,>).MakeGenericType(entity, request, detail, summary));
    }

    private static void AddHandler(IServiceCollection services, Type service, Type implementation) {
        services.TryAdd(ServiceDescriptor.KeyedScoped(service, ResourceConstants.Handlers.Default, implementation));
        services.TryAdd(ServiceDescriptor.Scoped(service, sp =>
            sp.GetRequiredKeyedService(service, ResourceConstants.Handlers.Default)));
    }

    private static void AddBuiltInMethods(
        ResourceRegistration             resource,
        List<ResourceMethodRegistration> methods,
        Type                             entity,
        Type                             detail
    ) {
        if (!typeof(ISoftDelete).IsAssignableFrom(entity)) {
            return;
        }

        AddSoftDeleteMethod(
            methods,
            Verbs.Undelete,
            Operations.Undelete,
            typeof(UndeleteHandler<,>).MakeGenericType(entity, detail),
            resource.Operations);
        AddSoftDeleteMethod(
            methods,
            Verbs.Expunge,
            Operations.Expunge,
            typeof(ExpungeHandler<>).MakeGenericType(entity),
            resource.Operations);
        AddSoftDeleteMethod(
            methods,
            Verbs.Purge,
            Operations.Purge,
            typeof(PurgeHandler<>).MakeGenericType(entity),
            resource.Operations,
            ResourceMethodScope.Collection);
    }

    private static void AddSoftDeleteMethod(
        List<ResourceMethodRegistration> methods,
        string                           verb,
        Operations                       operation,
        Type                             handler,
        IReadOnlyList<Operations>?        allowed,
        ResourceMethodScope              scope = ResourceMethodScope.Instance
    ) {
        if (allowed is not null && !allowed.Contains(operation)) {
            return;
        }

        if (methods.Any(m => string.Equals(m.Verb, verb, StringComparison.Ordinal))) {
            return;
        }

        methods.Add(new(verb, handler, scope));
    }
}
