using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Commands;
using Schemata.Scheduling.Skeleton.Commands;
using Schemata.Scheduling.Foundation.Handlers;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Foundation.Settlement;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Scheduling.Skeleton.Services;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Extension methods registering the Scheduling runtime host.</summary>
public static class SchemataSchedulingServiceCollectionExtensions
{
    /// <summary>
    ///     Registers the scheduler, dispatcher, operation service, and request handlers for the
    ///     default persisted entities <see cref="SchemataJob" /> and <see cref="SchemataJobExecution" />.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSchemataScheduling(this IServiceCollection services) {
        return services.AddSchemataScheduling<SchemataJob, SchemataJobExecution>();
    }

    /// <summary>
    ///     Registers the scheduler, dispatcher, operation service, and request handlers closed on
    ///     <typeparamref name="TJob" /> and <typeparamref name="TExecution" />.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSchemataScheduling<TJob, TExecution>(this IServiceCollection services)
        where TJob : SchemataJob, new()
        where TExecution : SchemataJobExecution, new() {
        services.AddDispatch();
        services.AddRequestContract<TriggerJobRequest<TExecution>, TExecution>(SchedulingConstants.Contracts.Trigger);
        services.AddRequestContract<ScheduleJobRequest<TJob>, TJob>(SchedulingConstants.Contracts.Schedule);
        services.AddRequestContract<UnscheduleJobRequest, Unit>(SchedulingConstants.Contracts.Unschedule);
        services.TryAddScoped<IRequestCodec<TriggerJobRequest<TExecution>, TExecution>, TriggerJobRequestCodec<TExecution>>();
        services.TryAddScoped<IRequestCodec<ScheduleJobRequest<TJob>, TJob>, ScheduleJobRequestCodec<TJob>>();
        services.TryAddScoped<IRequestCodec<UnscheduleJobRequest, Unit>, UnscheduleJobRequestCodec>();
        services.AddSchedulingExecution<TJob, TExecution>();
        services.AddHostedService<SchedulingInitializer<TJob, TExecution>>();
        services.AddHostedService(provider => provider.GetRequiredService<JobExecutionDispatcher<TJob, TExecution>>());
        return services;
    }

    /// <summary>
    ///     Registers the closed scheduling execution graph for the selected entities. The host owns
    ///     public request dispatch, message scopes and scheduling background services.
    /// </summary>
    public static IServiceCollection AddSchedulingExecution<TJob, TExecution>(this IServiceCollection services)
        where TJob : SchemataJob, new()
        where TExecution : SchemataJobExecution, new() {
        SchedulingLocalization.EnsureRegistered();
        services.AddOptions();
        services.TryAddSingleton<IScheduledJobRegistry, DefaultScheduledJobRegistry>();
        services.TryAddSingleton<IActiveExecutionRegistry, ActiveExecutionRegistry>();
        services.TryAddSingleton<JobExecutionDispatcher<TJob, TExecution>>();
        services.TryAddSingleton<DefaultScheduler<TJob, TExecution>>();
        services.TryAddSingleton<IScheduler<TJob, TExecution>>(provider => provider.GetRequiredService<DefaultScheduler<TJob, TExecution>>());
        services.TryAddSingleton<IScheduler>(provider => provider.GetRequiredService<IScheduler<TJob, TExecution>>());
        services.TryAddSingleton<IOperationService, DefaultOperationService<TJob, TExecution>>();
        services.TryAddSingleton<IJobExecutionState, JobExecutionState<TJob, TExecution>>();
        services.TryAddTransient<SchedulingHandlerSupport<TJob, TExecution>>();
        services.TryAddTransient<DefaultScheduleJobHandler<TJob, TExecution>>();
        services.TryAddTransient<DefaultUnscheduleJobHandler<TJob, TExecution>>();
        services.TryAddScoped<IScheduleTransaction<TJob, TExecution, IUnitOfWork>, ScheduleTransaction<TJob, TExecution>>();

        services.TryAddKeyedTransient<IRequestHandler<ScheduleJobRequest<TJob>, TJob>>(
            SchedulingConstants.Handlers.Default, (provider, _) => provider.GetRequiredService<DefaultScheduleJobHandler<TJob, TExecution>>());
        services.TryAddTransient<IRequestHandler<ScheduleJobRequest<TJob>, TJob>>(provider =>
            provider.GetRequiredKeyedService<IRequestHandler<ScheduleJobRequest<TJob>, TJob>>(
                SchedulingConstants.Handlers.Default));

        services.TryAddKeyedTransient<IRequestHandler<UnscheduleJobRequest, Unit>>(
            SchedulingConstants.Handlers.Default, (provider, _) => provider.GetRequiredService<DefaultUnscheduleJobHandler<TJob, TExecution>>());
        services.TryAddTransient<IRequestHandler<UnscheduleJobRequest, Unit>>(provider =>
            provider.GetRequiredKeyedService<IRequestHandler<UnscheduleJobRequest, Unit>>(
                SchedulingConstants.Handlers.Default));

        services.TryAddKeyedTransient<
            IRequestHandler<TriggerJobRequest<TExecution>, TExecution>,
            DefaultTriggerJobHandler<TJob, TExecution>>(SchedulingConstants.Handlers.Default);
        services.TryAddTransient<IRequestHandler<TriggerJobRequest<TExecution>, TExecution>>(provider =>
            provider.GetRequiredKeyedService<IRequestHandler<TriggerJobRequest<TExecution>, TExecution>>(
                SchedulingConstants.Handlers.Default));

        services.TryAddKeyedTransient<IRequestHandler<RescheduleJobRequest<TJob>, Unit>, DefaultRescheduleJobHandler<TJob, TExecution>>(
            SchedulingConstants.Handlers.Default);
        services.TryAddTransient<IRequestHandler<RescheduleJobRequest<TJob>, Unit>>(provider =>
            provider.GetRequiredKeyedService<IRequestHandler<RescheduleJobRequest<TJob>, Unit>>(
                SchedulingConstants.Handlers.Default));

        services.TryAddTransient<IJobSettlement<TJob, TExecution>, JobSettlement<TJob, TExecution>>();

        return services;
    }
}
