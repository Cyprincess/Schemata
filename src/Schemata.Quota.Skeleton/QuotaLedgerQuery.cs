using System;

namespace Schemata.Quota.Skeleton;

public sealed record QuotaLedgerCursor(DateTime? CreateTime, Guid Uid);

public sealed record QuotaLedgerQuery(
    QuotaScope Scope, QuotaSubject Subject, QuotaMetric? Metric, int PageSize, QuotaLedgerCursor? After = null);
