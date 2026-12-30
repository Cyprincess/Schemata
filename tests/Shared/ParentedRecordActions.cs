using System;
using System.Linq;
using System.Linq.Expressions;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Resource.Integration.Tests.Fixtures;
using Schemata.Security.Foundation;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Advisors;

namespace Schemata.Tests.ResourceTransport;

public sealed class ParentedRecordAction : ICommand<ParentedRecord>, IRequestPrincipal, ICanonicalName, IChild, IRequestIdentification
{
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
    public string? Parent { get; set; }
    public string? RequestId { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }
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

public sealed class MarkRecordHandler<TContext>(IDbContextFactory<TContext> factory)
    : IRequestHandler<ParentedRecordAction, ParentedRecord> where TContext : DbContext
{
    public async Task<ParentedRecord> HandleAsync(ParentedRecordAction request, AdviceContext context, CancellationToken ct = default) {
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.Set<ParentedRecord>().SingleAsync(row => row.CanonicalName == request.CanonicalName, ct);
        row.Note += ":instance";
        await db.SaveChangesAsync(ct);
        return row;
    }
}

public sealed class MarkRecordsHandler<TContext>(IDbContextFactory<TContext> factory)
    : IRequestHandler<ParentedRecordAction, ParentedRecord> where TContext : DbContext
{
    public async Task<ParentedRecord> HandleAsync(ParentedRecordAction request, AdviceContext context, CancellationToken ct = default) {
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.Set<ParentedRecord>().SingleAsync(row => "parents/" + row.ParentId == request.Parent, ct);
        row.Note += ":collection";
        await db.SaveChangesAsync(ct);
        return row;
    }
}

internal static class ParentedRecordActions
{
    public const string Record = "parents/allowed/records/one";
    public const string Sibling = "parents/sibling/records/two";

    public static ResourceMethodAttribute[] Methods<TContext>(bool reverse) where TContext : DbContext {
        var instance = new ResourceMethodAttribute("mark", typeof(MarkRecordHandler<TContext>));
        var collection = new ResourceMethodAttribute("markAll", typeof(MarkRecordsHandler<TContext>), ResourceMethodScope.Collection);
        return reverse ? [collection, instance] : [instance, collection];
    }

    public static void AddPolicy(IServiceCollection services) {
        services.AddScoped<IPermissionMatcher, DefaultPermissionMatcher>();
        services.TryAddScoped(typeof(IAccessProvider<,>), typeof(DefaultAccessProvider<,>));
        services.TryAddScoped(typeof(IEntitlementProvider<,>), typeof(DefaultEntitlementProvider<,>));
        services.AddKeyedSingleton<IResourceTargetPolicy, ParentedRecordTargetPolicy>(typeof(ParentedRecord));
        services.AddSingleton<IAccessProvider<ParentedRecord, ParentedRecordAction>, ParentedRecordAccess<ParentedRecordAction>>();
        services.AddSingleton<IEntitlementProvider<ParentedRecord, ParentedRecordRequest>, ParentedRecordEntitlement>();
    }

    public static async Task SeedAsync(DbContext db) {
        db.Set<ParentedRecord>().AddRange(
            new() { Uid = Guid.NewGuid(), Name = "one", CanonicalName = Record, ParentId = "allowed", Note = "initial" },
            new() { Uid = Guid.NewGuid(), Name = "two", CanonicalName = Sibling, ParentId = "sibling", Note = "initial" });
        await db.SaveChangesAsync();
    }
}

internal sealed class UseAddressedName : IResourceCreateAdvisor<ParentedRecord, ParentedRecordRequest, ParentedRecord>
{
    public int Order => 0;

    public Task<AdviseResult> AdviseAsync(AdviceContext ctx, ParentedRecordRequest request, ParentedRecord entity,
        ClaimsPrincipal? principal, HandledResponse<CreateResultBase<ParentedRecord>> handled, CancellationToken ct = default) {
        if (request.CanonicalName is { } name && ResourceNameDescriptor.ForType<ParentedRecord>().ParseCanonicalName(name) is { } target) {
            entity.Name = target.LeafName;
        }
        return Task.FromResult(AdviseResult.Continue);
    }
}

internal sealed class AddressedAdmission : IRepositoryAddAdvisor<ParentedRecord>
{
    public int Order => 1;

    public Task<AdviseResult> AdviseAsync(AdviceContext ctx, IRepository<ParentedRecord> repository,
        ParentedRecord entity, MutationOptions options, CancellationToken ct) {
        switch (entity.Note) {
            case null:
                throw new Schemata.Abstractions.Exceptions.InvalidArgumentException();
            case "skip":
                return Task.FromResult(AdviseResult.Handle);
            case "other-leaf":
                entity.Name = "substitute";
                break;
            case "other-parent":
                entity.ParentId = "substitute";
                break;
        }
        return Task.FromResult(AdviseResult.Continue);
    }
}
