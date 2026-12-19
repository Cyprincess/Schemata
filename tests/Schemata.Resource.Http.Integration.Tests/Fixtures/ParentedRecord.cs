using System;
using System.Linq.Expressions;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Messaging.Skeleton;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Advisors;

namespace Schemata.Resource.Http.Integration.Tests.Fixtures;

[CanonicalName("parents/{parent_id}/records/{record}")]
[Microsoft.EntityFrameworkCore.PrimaryKey(nameof(Uid))]
public sealed class ParentedRecord : IIdentifier, ICanonicalName {
    public Guid Uid { get; set; }
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
    public string? ParentId { get; set; } = "allowed";
    public string? Note { get; set; }
}

public sealed class ParentedRecordRequest : ICanonicalName, IChild, IRequestIdentification, IAllowMissing, IUpdateMask {
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
    public string? Parent { get; set; }
    public string? Note { get; set; }
    public string? RequestId { get; set; }
    public bool AllowMissing { get; set; }
    public string? UpdateMask { get; set; }
}

public sealed class ParentedRecordAction : ICommand<ParentedRecord>, IRequestPrincipal, ICanonicalName, IChild, IRequestIdentification
{
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
    public string? Parent { get; set; }
    public string? RequestId { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }
}

public sealed class ParentedRecordAccess<TRequest> : IAccessProvider<ParentedRecord, TRequest>
{
    public Task<AccessDecision> HasAccessAsync(ParentedRecord? entity, AccessContext<TRequest> context,
        ClaimsPrincipal? principal, CancellationToken ct = default) =>
        Task.FromResult(entity is { ParentId: "allowed" } && entity.Note != "revoked" ? AccessDecision.Allowed : AccessDecision.Denied);
}

public sealed class ParentedRecordEntitlement : IEntitlementProvider<ParentedRecord, ParentedRecordRequest>
{
    public Task<Expression<Func<ParentedRecord, bool>>?> GenerateEntitlementExpressionAsync(
        AccessContext<ParentedRecordRequest> context, ClaimsPrincipal? principal, CancellationToken ct = default) =>
        Task.FromResult<Expression<Func<ParentedRecord, bool>>?>(row => row.Note != "hidden");
}

public sealed class ParentedRecordTargetPolicy : IResourceTargetPolicy
{
    public Task<AccessDecision> EvaluateAsync(ResourceTarget target, ClaimsPrincipal? principal, CancellationToken ct = default) =>
        Task.FromResult(target switch {
            { Operation: "mark" or nameof(Operations.Create), Name: null, Parent: null } => AccessDecision.Allowed,
            { Operation: "mark" or nameof(Operations.Update), Name: "parents/allowed/records/one", Parent: null } => AccessDecision.Allowed,
            { Operation: "markAll", Name: null, Parent: "parents/sibling" } => AccessDecision.Allowed,
            _ => AccessDecision.Denied,
        });
}

public sealed class MarkRecordHandler(IDbContextFactory<TestDbContext> factory)
    : IRequestHandler<ParentedRecordAction, ParentedRecord>
{
    public async Task<ParentedRecord> HandleAsync(ParentedRecordAction request, AdviceContext context, CancellationToken ct = default) {
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.ParentedRecords.SingleAsync(row => row.CanonicalName == request.CanonicalName, ct);
        row.Note += ":instance";
        await db.SaveChangesAsync(ct);
        return row;
    }
}

public sealed class MarkRecordsHandler(IDbContextFactory<TestDbContext> factory)
    : IRequestHandler<ParentedRecordAction, ParentedRecord>
{
    public async Task<ParentedRecord> HandleAsync(ParentedRecordAction request, AdviceContext context, CancellationToken ct = default) {
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.ParentedRecords.SingleAsync(row => "parents/" + row.ParentId == request.Parent, ct);
        row.Note += ":collection";
        await db.SaveChangesAsync(ct);
        return row;
    }
}
