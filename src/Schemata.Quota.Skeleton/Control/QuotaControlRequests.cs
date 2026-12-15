using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Schemata.Abstractions;
using Schemata.Messaging.Skeleton;
using Schemata.Quota.Skeleton.Entities;

namespace Schemata.Quota.Skeleton.Control;

public sealed record ReserveQuotaControlRequest(
    string OperationId,
    string? RequestedSubject,
    IReadOnlyList<QuotaCharge> Charges,
    DateTimeOffset? ExpiresAt) : ICommand<QuotaReservationView>, IRequestPrincipal
{
    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }
}

public sealed record CommitQuotaControlRequest(Guid ReservationUid, string? RequestedSubject = null)
    : ICommand<QuotaReservationView>, IRequestPrincipal
{
    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }
}

public sealed record ReleaseQuotaControlRequest(Guid ReservationUid, string? RequestedSubject = null)
    : ICommand<QuotaReservationView>, IRequestPrincipal
{
    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }
}

public sealed record ListQuotaLedgerControlRequest(
    QuotaMetric? Metric, int PageSize, string? RequestedSubject, QuotaLedgerCursor? After = null)
    : IQuery<IReadOnlyList<SchemataQuotaLedgerEntry>>, IRequestPrincipal

{
    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }
}
