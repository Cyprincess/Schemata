using System;
using Schemata.Abstractions.Exceptions;
using Schemata.Quota.Skeleton;

namespace Schemata.Quota.Foundation.Algorithms;

public sealed class ConcurrencyQuotaAlgorithm : IQuotaAlgorithm
{
    public void ValidatePolicy(QuotaPolicy policy) => QuotaArithmetic.ValidateCapacity(policy);

    public long ComputeInitialAvailable(QuotaPolicy policy) => policy.Limit;

    public void ValidateReservation(QuotaPolicy policy, DateTimeOffset? expiresAt) {
        if (expiresAt is null) throw new InvalidArgumentException();
    }

    public QuotaDecision Evaluate(QuotaAlgorithmContext context) {
        var account = context.Account;
        if (!QuotaArithmetic.TryTotal(account.Committed, account.Reserved, context.Requested, context.Policy.Limit, out var total)) {
            return new(false, account.Committed, account.Reserved,
                QuotaArithmetic.Available(context.Policy.Limit, account.Committed, account.Reserved),
                account.WindowStart, TimeSpan.Zero, context.Segments);
        }

        return new(true, account.Committed, checked(account.Reserved + context.Requested),
            context.Policy.Limit - total, account.WindowStart, null, context.Segments);
    }

    public QuotaAccountTransition Settle(QuotaSettlementContext context) {
        var reserved = context.Account.Reserved - Math.Min(context.Amount, context.Account.Reserved);
        return new(context.Account.Committed, reserved,
            QuotaArithmetic.Available(context.Policy.Limit, context.Account.Committed, reserved),
            context.Account.WindowStart, context.Segments);
    }
}
