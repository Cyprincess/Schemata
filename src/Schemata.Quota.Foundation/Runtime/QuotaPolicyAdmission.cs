#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Quota.Skeleton;
using Schemata.Quota.Skeleton.Control;
using Schemata.Security.Skeleton;

namespace Schemata.Quota.Foundation.Runtime;

internal sealed class QuotaPolicyAdmission(IServiceProvider services)
    : IRequestPipelineAdvisor<ReserveQuotaControlRequest, QuotaReservationView>
{
    public int Order => SecurityOrders.Validation;

    internal static (string Name, int Version, QuotaMetric Metric) Key(QuotaMetric metric, QuotaPolicy policy) =>
        (policy.Name, policy.Version, metric);

    public Task<QuotaReservationView> AdviseAsync(
        AdviceContext                                    context,
        ReserveQuotaControlRequest                       request,
        RequestHandlerContinuation<QuotaReservationView> next,
        CancellationToken                                ct = default
    ) {
        if (request.Charges is { } charges) {
            RequireAllowed(charges);
        }

        return next(ct);
    }

    internal void RequireAllowed(IReadOnlyList<QuotaCharge> charges) {
        foreach (var charge in charges) {
            if (charge?.Policy is not { } policy) {
                throw new InvalidArgumentException();
            }

            if (!services.GetKeyedServices<QuotaPolicy>(Key(charge.Metric, policy)).Contains(policy)) {
                throw new PermissionDeniedException();
            }
        }
    }
}
