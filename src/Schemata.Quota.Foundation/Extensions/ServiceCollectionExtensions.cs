using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Quota.Foundation.Algorithms;
using Schemata.Quota.Foundation.Handlers;
using Schemata.Quota.Foundation.Jobs;
using Schemata.Quota.Foundation.Runtime;
using Schemata.Quota.Skeleton;
using Schemata.Quota.Skeleton.Control;
using Schemata.Quota.Skeleton.Entities;

namespace Microsoft.Extensions.DependencyInjection;

public static class ServiceCollectionExtensions
{
    /// <summary>
    ///     Enables policy admission for remote reservations and accepts this exact policy for the given metric.
    ///     Call for each allowed policy and metric. Local <see cref="IQuotaAccounting" /> calls are unaffected.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="metric">The metric for which the policy is accepted.</param>
    /// <param name="policy">The policy definition supplied by the application.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddQuotaPolicy(this IServiceCollection services, QuotaMetric metric, QuotaPolicy policy) {
        ArgumentNullException.ThrowIfNull(policy);
        var key = QuotaPolicyAdmission.Key(metric, policy);
        foreach (var descriptor in services) {
            if (!descriptor.IsKeyedService || descriptor.ServiceType != typeof(QuotaPolicy) || !Equals(descriptor.ServiceKey, key)) {
                continue;
            }

            if (descriptor.KeyedImplementationInstance is QuotaPolicy existing) {
                if (existing == policy) {
                    return services;
                }

                throw new InvalidOperationException(
                    $"Conflicting quota policy '{policy.Name}' version {policy.Version} is already registered for metric '{metric.Value}'.");
            }
        }

        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRequestPipelineAdvisor<ReserveQuotaControlRequest, QuotaReservationView>, QuotaPolicyAdmission>());
        services.AddKeyedSingleton(key, policy);
        return services;
    }

    public static IServiceCollection AddSchemataQuotaAccounting(this IServiceCollection services) {
        services.AddDispatch();
        services.AddRequestContract<ReserveQuotaControlRequest, QuotaReservationView>(QuotaConstants.Contracts.Reserve);
        services.AddRequestContract<CommitQuotaControlRequest, QuotaReservationView>(QuotaConstants.Contracts.Commit);
        services.AddRequestContract<ReleaseQuotaControlRequest, QuotaReservationView>(QuotaConstants.Contracts.Release);
        services.AddRequestContract<ListQuotaLedgerControlRequest, IReadOnlyList<SchemataQuotaLedgerEntry>>(QuotaConstants.Contracts.ListLedger);
        services.TryAddTransient<IQuotaStore, RepositoryQuotaStore>();

        services.TryAddScoped<QuotaReservationSettlement>();
        services.TryAddScoped<IQuotaAccounting, QuotaAccountingService>();
        services.TryAddScoped<IQuotaSubjectResolver, PrincipalQuotaSubjectResolver>();
        services.TryAddScoped<QuotaControlHandler>();
        services.TryAddScoped<IRequestHandler<ReserveQuotaControlRequest, QuotaReservationView>>(sp => sp.GetRequiredService<QuotaControlHandler>());
        services.TryAddScoped<IRequestHandler<CommitQuotaControlRequest, QuotaReservationView>>(sp => sp.GetRequiredService<QuotaControlHandler>());
        services.TryAddScoped<IRequestHandler<ReleaseQuotaControlRequest, QuotaReservationView>>(sp => sp.GetRequiredService<QuotaControlHandler>());
        services.TryAddScoped<IRequestHandler<ListQuotaLedgerControlRequest, IReadOnlyList<SchemataQuotaLedgerEntry>>>(sp => sp.GetRequiredService<QuotaControlHandler>());
        services.TryAddKeyedScoped<IQuotaAlgorithm, FixedWindowQuotaAlgorithm>(QuotaConstants.Algorithms.FixedWindow);
        services.TryAddKeyedScoped<IQuotaAlgorithm, SlidingWindowQuotaAlgorithm>(QuotaConstants.Algorithms.SlidingWindow);
        services.TryAddKeyedScoped<IQuotaAlgorithm, TokenBucketQuotaAlgorithm>(QuotaConstants.Algorithms.TokenBucket);
        services.TryAddKeyedScoped<IQuotaAlgorithm, ConcurrencyQuotaAlgorithm>(QuotaConstants.Algorithms.Concurrency);
        services.AddScheduledJob<QuotaExpiryJob>();
        return services;
    }
}
