using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Flow.Foundation;
using Schemata.Flow.Foundation.Advisors;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Foundation.Handlers;
using Schemata.Flow.Foundation.Linking;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Dispatch;
using Schemata.Resource.Skeleton;
using Schemata.Resource.Skeleton.Commands;
using ProcessDefinitionInfo = Schemata.Flow.Skeleton.Models.ProcessDefinitionInfo;
using ProcessSnapshot = Schemata.Flow.Skeleton.Models.ProcessSnapshot;
using StartProcessInstanceRequest = Schemata.Flow.Skeleton.Models.StartProcessInstanceRequest;
using CompleteActivityResourceRequest = Schemata.Flow.Skeleton.Models.CompleteActivityRequest;
using CorrelateMessageResourceRequest = Schemata.Flow.Skeleton.Models.CorrelateMessageRequest;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
///     Extension methods registering the Flow runtime host.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    ///     Registers the runtime host for the default Flow entity types.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSchemataFlow(this IServiceCollection services) {
        return services.AddSchemataFlow<
            SchemataProcess, SchemataProcessToken, SchemataProcessTransition,
            SchemataProcessCompensation, SchemataProcessParticipant, SchemataProcessSource>();
    }

    /// <summary>
    ///     Registers the process registry, persistence, runner, lifecycle notifier, source-projection
    ///     advisor, and the resource-method handlers closed on the host-selected entity types. The
    ///     registry is built once and seeded from the process configurations declared on
    ///     <c>SchemataFlowOptions</c>.
    /// </summary>
    /// <typeparam name="TProcess">The persisted process entity type registered by the host.</typeparam>
    /// <typeparam name="TToken">The persisted token entity type registered by the host.</typeparam>
    /// <typeparam name="TTransition">The persisted transition entity type registered by the host.</typeparam>
    /// <typeparam name="TCompensation">The persisted compensation entity type registered by the host.</typeparam>
    /// <typeparam name="TParticipant">The persisted participant entity type registered by the host.</typeparam>
    /// <typeparam name="TSource">The persisted source-binding entity type registered by the host.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSchemataFlow<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>(
        this IServiceCollection services
    )
        where TProcess : SchemataProcess, new()
        where TToken : SchemataProcessToken, new()
        where TTransition : SchemataProcessTransition, new()
        where TCompensation : SchemataProcessCompensation, new()
        where TParticipant : SchemataProcessParticipant, new()
        where TSource : SchemataProcessSource, new() {
        FlowLocalization.EnsureRegistered();
        services.AddDispatch();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRequestFailureCodec, FlowFailureCodec>());
        services.AddSchemataLinkContributor<FlowLinkContributor<TProcess, TToken, TTransition>>();

        services.TryAddSingleton<IProcessRegistry>(sp => {
            var registry = ActivatorUtilities.CreateInstance<ProcessRegistry>(sp);
            var configs  = sp.GetRequiredService<IOptions<SchemataFlowOptions>>().Value.Configurations;
            foreach (var config in configs) {
                registry.Register(config);
            }

            return registry;
        });

        services.TryAddEnumerable(ServiceDescriptor.Scoped(
            typeof(IFlowSourceAdvisor<>),
            typeof(AdviceSourceProjection<>)));

        services.AddRequestContract<ListProcessDefinitionsQuery, IReadOnlyList<ProcessDefinitionInfo>>(FlowConstants.Contracts.ListDefinitions);
        services.AddRequestContract<ResourceMethodRequest<TProcess, StartProcessRequest, SchemataProcess>, SchemataProcess>(FlowConstants.Contracts.Start);
        services.AddRequestContract<ResourceMethodRequest<TProcess, CompleteActivityRequest, ProcessSnapshot>, ProcessSnapshot>(FlowConstants.Contracts.Complete);
        services.AddRequestContract<ResourceMethodRequest<TProcess, CorrelateMessageRequest, ProcessSnapshot>, ProcessSnapshot>(FlowConstants.Contracts.Correlate);
        services.AddRequestContract<ResourceMethodRequest<TProcess, ThrowSignalRequest, IReadOnlyList<SignalDeliveryResult>>, IReadOnlyList<SignalDeliveryResult>>(FlowConstants.Contracts.Signal);
        services.AddRequestContract<ResourceMethodRequest<TProcess, TerminateProcessRequest, ProcessSnapshot>, ProcessSnapshot>(FlowConstants.Contracts.Terminate);
        services.AddRequestContract<ResourceMethodRequest<TToken, CancelTokenRequest, ProcessSnapshot>, ProcessSnapshot>(FlowConstants.Contracts.CancelToken);
        services.AddRequestContract<ResourceMethodRequest<TProcess, RunEventRequest, ProcessSnapshot>, ProcessSnapshot>(FlowConstants.Contracts.RunEvent);

        services.TryAddScoped<IRequestCodec<ListProcessDefinitionsQuery, IReadOnlyList<ProcessDefinitionInfo>>, ListProcessDefinitionsQueryCodec>();
        services.TryAddScoped<IRequestCodec<ResourceMethodRequest<TProcess, StartProcessRequest, SchemataProcess>, SchemataProcess>, StartProcessMethodRequestCodec<TProcess>>();
        services.TryAddScoped<IRequestCodec<ResourceMethodRequest<TProcess, CompleteActivityRequest, ProcessSnapshot>, ProcessSnapshot>>(_ =>
            new FlowCommandSnapshotCodec<TProcess, CompleteActivityRequest, TProcess, TToken, TTransition>(
                FlowConstants.Operations.Complete,
                static request => !string.IsNullOrWhiteSpace(request.ProcessCanonicalName)));
        services.TryAddScoped<IRequestCodec<ResourceMethodRequest<TProcess, CorrelateMessageRequest, ProcessSnapshot>, ProcessSnapshot>, CorrelateMessageMethodRequestCodec<TProcess, TToken, TTransition>>();
        services.TryAddScoped<IRequestCodec<ResourceMethodRequest<TProcess, ThrowSignalRequest, IReadOnlyList<SignalDeliveryResult>>, IReadOnlyList<SignalDeliveryResult>>, ThrowSignalMethodRequestCodec<TProcess>>();
        services.TryAddScoped<IRequestCodec<ResourceMethodRequest<TProcess, TerminateProcessRequest, ProcessSnapshot>, ProcessSnapshot>>(_ =>
            new FlowCommandSnapshotCodec<TProcess, TerminateProcessRequest, TProcess, TToken, TTransition>(
                FlowConstants.Operations.Terminate,
                static request => !string.IsNullOrWhiteSpace(request.ProcessCanonicalName)));
        services.TryAddScoped<IRequestCodec<ResourceMethodRequest<TToken, CancelTokenRequest, ProcessSnapshot>, ProcessSnapshot>>(_ =>
            new FlowCommandSnapshotCodec<TToken, CancelTokenRequest, TProcess, TToken, TTransition>(
                FlowConstants.Operations.Cancel,
                static request => !string.IsNullOrWhiteSpace(request.ProcessCanonicalName)
                               && !string.IsNullOrWhiteSpace(request.TokenCanonicalName)));
        services.TryAddScoped<IRequestCodec<ResourceMethodRequest<TProcess, RunEventRequest, ProcessSnapshot>, ProcessSnapshot>, RunEventMethodRequestCodec<TProcess, TToken, TTransition>>();

        // Closed codecs for Flow's HTTP/gRPC Resource transport envelopes; Resource owns their contracts.
        AddMountedCodec<ResourceMethodRequest<TProcess, StartProcessInstanceRequest, SchemataProcess>, SchemataProcess,
            FlowResourceStartCodec<TProcess>>(services);
        AddMountedCodec<ResourceMethodRequest<TProcess, CompleteActivityResourceRequest, ProcessSnapshot>, ProcessSnapshot,
            FlowResourceSnapshotCodec<TProcess, CompleteActivityResourceRequest, TProcess, TToken, TTransition>>(services);
        AddMountedCodec<ResourceMethodRequest<TProcess, CorrelateMessageResourceRequest, ProcessSnapshot>, ProcessSnapshot,
            FlowResourceSnapshotCodec<TProcess, CorrelateMessageResourceRequest, TProcess, TToken, TTransition>>(services);
        AddMountedCodec<ResourceMethodRequest<TProcess, TerminateProcessResourceRequest, ProcessSnapshot>, ProcessSnapshot,
            FlowResourceSnapshotCodec<TProcess, TerminateProcessResourceRequest, TProcess, TToken, TTransition>>(services);
        AddMountedCodec<ResourceMethodRequest<TToken, CancelTokenResourceRequest, ProcessSnapshot>, ProcessSnapshot,
            FlowResourceSnapshotCodec<TToken, CancelTokenResourceRequest, TProcess, TToken, TTransition>>(services);

        return services.AddFlowExecution<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>();
    }

    private static void AddMountedCodec<TRequest, TResponse, TCodec>(IServiceCollection services)
        where TRequest : IRequest<TResponse>
        where TCodec : class, IRequestCodec<TRequest, TResponse> {
        services.TryAddEnumerable(ServiceDescriptor.KeyedScoped<IRequestCodec<TRequest, TResponse>, TCodec>(ResourceConstants.Handlers.Default));
        services.TryAddScoped<IRequestCodec<TRequest, TResponse>>(sp =>
            sp.GetRequiredKeyedService<IRequestCodec<TRequest, TResponse>>(ResourceConstants.Handlers.Default));
    }

    /// <summary>
    ///     Registers the closed Flow access graph for the default entity types.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddFlowAccessExecution(this IServiceCollection services) {
        return services.AddFlowAccessExecution<SchemataProcess, SchemataProcessToken, SchemataProcessParticipant>();
    }

    /// <summary>
    ///     Registers the closed Flow access graph — subject resolution, participant policy, and the
    ///     participant manager — that tenant execution callbacks mirror when the host enables Flow
    ///     authorization. The graph resolves its dependencies through the composing scope.
    /// </summary>
    /// <typeparam name="TProcess">The persisted process entity type registered by the host.</typeparam>
    /// <typeparam name="TToken">The persisted token entity type registered by the host.</typeparam>
    /// <typeparam name="TParticipant">The persisted participant entity type registered by the host.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddFlowAccessExecution<TProcess, TToken, TParticipant>(this IServiceCollection services)
        where TProcess : SchemataProcess
        where TToken : SchemataProcessToken
        where TParticipant : SchemataProcessParticipant, new() {
        services.TryAddScoped<IFlowSubjectResolver, FlowSubjectResolver>();
        services.TryAddScoped<FlowAccessPolicy<TProcess, TToken, TParticipant>>();
        services.TryAddScoped<FlowParticipantManager<TProcess, TToken, TParticipant>>();
        return services;
    }

    /// <summary>
    ///     Registers Flow handlers for the default entity types, using the host's dispatch configuration.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddFlowExecution(this IServiceCollection services) {
        return services.AddFlowExecution<
            SchemataProcess, SchemataProcessToken, SchemataProcessTransition,
            SchemataProcessCompensation, SchemataProcessParticipant, SchemataProcessSource>();
    }

    /// <summary>
    ///     Registers the runner, persistence, handlers and resource-method forwarders for the selected
    ///     entities. The host owns the dispatcher, process registry and open-generic source advisor.
    /// </summary>
    /// <typeparam name="TProcess">The persisted process entity type registered by the host.</typeparam>
    /// <typeparam name="TToken">The persisted token entity type registered by the host.</typeparam>
    /// <typeparam name="TTransition">The persisted transition entity type registered by the host.</typeparam>
    /// <typeparam name="TCompensation">The persisted compensation entity type registered by the host.</typeparam>
    /// <typeparam name="TParticipant">The persisted participant entity type registered by the host.</typeparam>
    /// <typeparam name="TSource">The persisted source-binding entity type registered by the host.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddFlowExecution<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>(
        this IServiceCollection services
    )
        where TProcess : SchemataProcess, new()
        where TToken : SchemataProcessToken, new()
        where TTransition : SchemataProcessTransition, new()
        where TCompensation : SchemataProcessCompensation, new()
        where TParticipant : SchemataProcessParticipant, new()
        where TSource : SchemataProcessSource, new() {
        FlowLocalization.EnsureRegistered();

        services.TryAddSingleton<ProcessPersistence<TProcess, TToken, TTransition, TCompensation, TSource>>();
        services.TryAddScoped<ProcessLifecycleNotifier>();
        services.TryAddScoped<FlowHandlerSupport<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>>();
        services.TryAddScoped<FlowRunner<TProcess, TToken>>();
        services.TryAddScoped<IFlowRunner<TProcess, TToken>>(sp => sp.GetRequiredService<FlowRunner<TProcess, TToken>>());
        services.TryAddScoped<FlowSourceLoader>();
        services.TryAddScoped<FlowStartProcessHandler>();
        services.TryAddScoped<CompleteActivityHandler>();
        services.TryAddScoped<CorrelateMessageHandler>();
        services.TryAddScoped<ThrowSignalHandler>();
        services.TryAddScoped<TerminateProcessHandler>();
        services.TryAddScoped<CancelTokenHandler<TToken>>();

        services.TryAddKeyedTransient<IRequestHandler<StartProcessRequest, SchemataProcess>, DefaultStartProcessHandler<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>>(
            FlowConstants.Handlers.Default);
        services.TryAddTransient<IRequestHandler<StartProcessRequest, SchemataProcess>>(sp =>
            sp.GetRequiredKeyedService<IRequestHandler<StartProcessRequest, SchemataProcess>>(
                FlowConstants.Handlers.Default));

        services.TryAddKeyedTransient<IRequestHandler<CompleteActivityRequest, ProcessSnapshot>, DefaultCompleteActivityHandler<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>>(
            FlowConstants.Handlers.Default);
        services.TryAddTransient<IRequestHandler<CompleteActivityRequest, ProcessSnapshot>>(sp =>
            sp.GetRequiredKeyedService<IRequestHandler<CompleteActivityRequest, ProcessSnapshot>>(
                FlowConstants.Handlers.Default));

        services.TryAddKeyedTransient<IRequestHandler<CorrelateMessageRequest, ProcessSnapshot>, DefaultCorrelateMessageHandler<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>>(
            FlowConstants.Handlers.Default);
        services.TryAddTransient<IRequestHandler<CorrelateMessageRequest, ProcessSnapshot>>(sp =>
            sp.GetRequiredKeyedService<IRequestHandler<CorrelateMessageRequest, ProcessSnapshot>>(
                FlowConstants.Handlers.Default));

        services.TryAddKeyedTransient<IRequestHandler<RunEventRequest, ProcessSnapshot>, DefaultRunEventHandler<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>>(
            FlowConstants.Handlers.Default);
        services.TryAddTransient<IRequestHandler<RunEventRequest, ProcessSnapshot>>(sp =>
            sp.GetRequiredKeyedService<IRequestHandler<RunEventRequest, ProcessSnapshot>>(
                FlowConstants.Handlers.Default));

        services.TryAddKeyedTransient<IRequestHandler<RunTimerRequest, ProcessSnapshot>, DefaultRunTimerHandler<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>>(
            FlowConstants.Handlers.Default);
        services.TryAddTransient<IRequestHandler<RunTimerRequest, ProcessSnapshot>>(sp =>
            sp.GetRequiredKeyedService<IRequestHandler<RunTimerRequest, ProcessSnapshot>>(
                FlowConstants.Handlers.Default));

        services.TryAddKeyedTransient<
            IRequestHandler<ThrowSignalRequest, IReadOnlyList<SignalDeliveryResult>>,
            DefaultThrowSignalHandler<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>>(FlowConstants.Handlers.Default);
        services.TryAddTransient<IRequestHandler<ThrowSignalRequest, IReadOnlyList<SignalDeliveryResult>>>(sp =>
            sp.GetRequiredKeyedService<IRequestHandler<ThrowSignalRequest, IReadOnlyList<SignalDeliveryResult>>>(
                FlowConstants.Handlers.Default));

        services.TryAddKeyedTransient<IRequestHandler<DeliverSignalRequest, SignalDeliveryResult>, DefaultDeliverSignalHandler<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>>(
            FlowConstants.Handlers.Default);
        services.TryAddTransient<IRequestHandler<DeliverSignalRequest, SignalDeliveryResult>>(sp =>
            sp.GetRequiredKeyedService<IRequestHandler<DeliverSignalRequest, SignalDeliveryResult>>(
                FlowConstants.Handlers.Default));

        services.TryAddKeyedTransient<IRequestHandler<DeliverMatchedCatchRequest, SignalDeliveryResult>, DefaultDeliverMatchedCatchHandler<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>>(
            FlowConstants.Handlers.Default);
        services.TryAddTransient<IRequestHandler<DeliverMatchedCatchRequest, SignalDeliveryResult>>(sp =>
            sp.GetRequiredKeyedService<IRequestHandler<DeliverMatchedCatchRequest, SignalDeliveryResult>>(
                FlowConstants.Handlers.Default));

        services.TryAddKeyedTransient<IRequestHandler<TerminateProcessRequest, ProcessSnapshot>, DefaultTerminateProcessHandler<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>>(
            FlowConstants.Handlers.Default);
        services.TryAddTransient<IRequestHandler<TerminateProcessRequest, ProcessSnapshot>>(sp =>
            sp.GetRequiredKeyedService<IRequestHandler<TerminateProcessRequest, ProcessSnapshot>>(
                FlowConstants.Handlers.Default));

        services.TryAddKeyedTransient<IRequestHandler<CancelTokenRequest, ProcessSnapshot>, DefaultCancelTokenHandler<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>>(
            FlowConstants.Handlers.Default);
        services.TryAddTransient<IRequestHandler<CancelTokenRequest, ProcessSnapshot>>(sp =>
            sp.GetRequiredKeyedService<IRequestHandler<CancelTokenRequest, ProcessSnapshot>>(
                FlowConstants.Handlers.Default));

        services.TryAddTransient<IRequestHandler<ResourceMethodRequest<TProcess, StartProcessRequest, SchemataProcess>, SchemataProcess>, ResourceMethodForwardHandler<TProcess, StartProcessRequest, SchemataProcess>>();
        services.TryAddTransient<IRequestHandler<ResourceMethodRequest<TProcess, CompleteActivityRequest, ProcessSnapshot>, ProcessSnapshot>, ResourceMethodForwardHandler<TProcess, CompleteActivityRequest, ProcessSnapshot>>();
        services.TryAddTransient<IRequestHandler<ResourceMethodRequest<TProcess, CorrelateMessageRequest, ProcessSnapshot>, ProcessSnapshot>, ResourceMethodForwardHandler<TProcess, CorrelateMessageRequest, ProcessSnapshot>>();
        services.TryAddTransient<IRequestHandler<ResourceMethodRequest<TProcess, ThrowSignalRequest, IReadOnlyList<SignalDeliveryResult>>, IReadOnlyList<SignalDeliveryResult>>, ResourceMethodForwardHandler<TProcess, ThrowSignalRequest, IReadOnlyList<SignalDeliveryResult>>>();
        services.TryAddTransient<IRequestHandler<ResourceMethodRequest<TProcess, DeliverSignalRequest, SignalDeliveryResult>, SignalDeliveryResult>, ResourceMethodForwardHandler<TProcess, DeliverSignalRequest, SignalDeliveryResult>>();
        services.TryAddTransient<IRequestHandler<ResourceMethodRequest<TProcess, TerminateProcessRequest, ProcessSnapshot>, ProcessSnapshot>, ResourceMethodForwardHandler<TProcess, TerminateProcessRequest, ProcessSnapshot>>();
        services.TryAddTransient<IRequestHandler<ResourceMethodRequest<TToken, CancelTokenRequest, ProcessSnapshot>, ProcessSnapshot>, ResourceMethodForwardHandler<TToken, CancelTokenRequest, ProcessSnapshot>>();
        services.TryAddTransient<IRequestHandler<ResourceMethodRequest<TProcess, RunEventRequest, ProcessSnapshot>, ProcessSnapshot>, ResourceMethodForwardHandler<TProcess, RunEventRequest, ProcessSnapshot>>();

        services.TryAddKeyedTransient<
            IRequestHandler<ListProcessDefinitionsQuery, IReadOnlyList<ProcessDefinitionInfo>>,
            DefaultListProcessDefinitionsHandler>(FlowConstants.Handlers.Default);
        services.TryAddTransient<IRequestHandler<ListProcessDefinitionsQuery, IReadOnlyList<ProcessDefinitionInfo>>>(sp =>
            sp.GetRequiredKeyedService<IRequestHandler<ListProcessDefinitionsQuery, IReadOnlyList<ProcessDefinitionInfo>>>(
                FlowConstants.Handlers.Default));

        return services;
    }
}
