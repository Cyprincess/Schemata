using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Messaging.Skeleton;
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
        services.TryAddScoped<QuotaPolicyAdmission>();
        services.AddKeyedSingleton(QuotaPolicyAdmission.Key(metric, policy), policy);
        return services;
    }

    public static IServiceCollection AddSchemataQuotaAccounting(this IServiceCollection services) {
        services.AddInProcessRequestDispatcher();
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
