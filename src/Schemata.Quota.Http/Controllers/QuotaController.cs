using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Schemata.Abstractions.Exceptions;
using Schemata.Messaging.Skeleton;
using Schemata.Quota.Http.Models;
using Schemata.Quota.Skeleton;
using Schemata.Quota.Skeleton.Control;
using Schemata.Quota.Skeleton.Entities;

namespace Schemata.Quota.Http.Controllers;

[ApiController]
[Route("~/v1")]
public sealed class QuotaController(IRequestDispatcher dispatcher) : ControllerBase
{
    [HttpPost("quota:reserve")]
    public async Task<ActionResult<QuotaReservationResponse>> Reserve(
        [FromBody] ReserveQuotaRequest request,
        CancellationToken ct
    ) {
        var control = new ReserveQuotaControlRequest(request.OperationId, request.RequestedSubject,
            request.Charges.ConvertAll(charge => charge.ToCharge()), request.ExpiresAt) { Principal = User };
        var result = await dispatcher.SendAsync<ReserveQuotaControlRequest, QuotaReservationView>(control, ct);
        return Ok(QuotaReservationResponse.From(result));
    }

    [HttpPost("quota:commit")]
    public async Task<ActionResult<QuotaReservationResponse>> Commit(
        [FromBody] SettleQuotaRequest request,
        CancellationToken ct
    ) {
        var control = new CommitQuotaControlRequest(request.ReservationUid, request.RequestedSubject) { Principal = User };
        var result = await dispatcher.SendAsync<CommitQuotaControlRequest, QuotaReservationView>(control, ct);
        return Ok(QuotaReservationResponse.From(result));
    }

    [HttpPost("quota:release")]
    public async Task<ActionResult<QuotaReservationResponse>> Release(
        [FromBody] SettleQuotaRequest request,
        CancellationToken ct
    ) {
        var control = new ReleaseQuotaControlRequest(request.ReservationUid, request.RequestedSubject) { Principal = User };
        var result = await dispatcher.SendAsync<ReleaseQuotaControlRequest, QuotaReservationView>(control, ct);
        return Ok(QuotaReservationResponse.From(result));
    }

    [HttpGet("quota/ledger")]
    public async Task<ActionResult<QuotaLedgerResponse>> Ledger(
        [FromQuery] string? metric,
        [FromQuery(Name = "page_size")] int pageSize = 100,
        [FromQuery(Name = "requested_subject")] string? requestedSubject = null,
        [FromQuery(Name = "after_create_time")] DateTimeOffset? afterCreateTime = null,
        [FromQuery(Name = "after_uid")] Guid? afterUid = null,
        CancellationToken ct = default
    ) {
        if (afterCreateTime is not null && afterUid is null) throw new InvalidArgumentException();
        var after = afterUid is { } uid ? new QuotaLedgerCursor(afterCreateTime?.UtcDateTime, uid) : null;
        var control = new ListQuotaLedgerControlRequest(metric is null ? null : new QuotaMetric(metric),
            pageSize, requestedSubject, after) { Principal = User };
        var result = await dispatcher.SendAsync<ListQuotaLedgerControlRequest, IReadOnlyList<SchemataQuotaLedgerEntry>>(control, ct);
        return Ok(QuotaLedgerResponse.From(result));
    }
}

