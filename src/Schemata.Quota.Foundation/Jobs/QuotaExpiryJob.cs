using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Quota.Skeleton;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Attributes;

namespace Schemata.Quota.Foundation.Jobs;

[ScheduledJob(QuotaConstants.Jobs.Expiry)]
public sealed class QuotaExpiryJob(IQuotaAccounting accounting) : IScheduledJob
{
    public Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
        var targeted = context.Variables.TryGetValue(QuotaConstants.Jobs.ReservationUidVariable, out var uid);
        if (context.Variables.TryGetValue(QuotaConstants.Jobs.SweepVariable, out var sweep)) {
            if (targeted || !string.Equals(sweep, "true", StringComparison.Ordinal)) {
                throw new InvalidOperationException("A quota expiry sweep cannot target a reservation.");
            }

            return accounting.SweepExpiredAsync(ct);
        }

        if (!targeted || !Guid.TryParse(uid, out var reservationUid) || reservationUid == Guid.Empty) {
            throw new InvalidOperationException("The quota expiry trigger requires a reservation UID.");
        }

        return accounting.ExpireAsync(reservationUid, ct: ct).AsTask();
    }
}
