using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Security.Foundation;
using Schemata.Security.Skeleton;

namespace Schemata.Resource.Integration.Tests.Fixtures;

[CanonicalName("parents/{parent_id}/records/{record}")]
[Microsoft.EntityFrameworkCore.PrimaryKey(nameof(Uid))]
public sealed class ParentedRecord : IIdentifier, ICanonicalName
{
    public Guid Uid { get; set; }
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
    public string? ParentId { get; set; } = "allowed";
    public string? Note { get; set; }
}

public sealed class ParentedRecordRequest : ICanonicalName, IChild, IRequestIdentification, IAllowMissing, IUpdateMask, IValidation
{
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
    public string? Parent { get; set; }
    public string? Note { get; set; }
    public string? RequestId { get; set; }
    public bool AllowMissing { get; set; }
    public string? UpdateMask { get; set; }
    public bool ValidateOnly { get; set; }
}

public sealed class ParentedRecordAccess<TRequest> : IAccessProvider<ParentedRecord, TRequest>
{
    public Task<AccessDecision> HasAccessAsync(ParentedRecord? entity, AccessContext<TRequest> context,
        ClaimsPrincipal? principal, CancellationToken ct = default) =>
        Task.FromResult(entity is { ParentId: "allowed" } && entity.Note != "revoked" ? AccessDecision.Allowed : AccessDecision.Denied);
}

internal static class ParentedRecordServices
{
    public static void AddParentedRecordCreateAccess(this IServiceCollection services) {
        services.AddSingleton<IAccessProvider<ParentedRecord, ParentedRecordRequest>, ParentedRecordAccess<ParentedRecordRequest>>();
        services.AddSingleton<IPermissionResolver, DefaultPermissionResolver>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IResourceCreateAdvisor<ParentedRecord, ParentedRecordRequest, ParentedRecord>,
            ResourceCreateAccessAdvisor<ParentedRecord, ParentedRecordRequest, ParentedRecord>>());
    }
}
