using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Services;
using Schemata.Scim.Entities;
using Schemata.Scim.Services;

namespace Schemata.Identity.Scim.Integration.Tests.Fixtures;

internal sealed class StaleIdentityUpdate<TEntity> : IRepositoryUpdateAdvisor<TEntity>
    where TEntity : class, IConcurrency
{
    public int Order => 0;

    public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<TEntity> repository,
        TEntity entity, MutationOptions options, CancellationToken ct) {
        entity.Timestamp = Guid.Empty;
        return Task.FromResult(AdviseResult.Continue);
    }
}

internal sealed class AbortAfterUserUpdate : IResourceMutationCommittedAdvisor<SchemataUser>
{
    public int Order => 0;

    public Func<CancellationToken, Task>? Prepare(SchemataUser entity, Operations operation) =>
        operation == Operations.Update ? _ => Task.FromException(new AbortedException()) : null;
}

internal sealed class CasePreservingNormalizer : ILookupNormalizer
{
    public string? NormalizeName(string? name) => name;
    public string? NormalizeEmail(string? email) => email;
}

internal sealed class WordSeparatingNormalizer : ILookupNormalizer, IUserNameComparison
{
    public string? NormalizeName(string? name) {
        if (name is null) {
            return null;
        }

        var comparison = PrepareComparison(name);
        return comparison == comparison.Trim() ? comparison : throw new FormatException("A complete name needs both ends.");
    }

    public string? NormalizeEmail(string? email) => email;
    public string PrepareComparison(string input) => input.Replace('_', ' ').ToUpperInvariant();
}

internal sealed class MutationVeto
{
    public bool Delete { get; set; }
}

internal sealed class VetoIdentityMutation<TEntity>(MutationVeto veto) :
    IRepositoryAddAdvisor<TEntity>, IRepositoryUpdateAdvisor<TEntity>, IRepositoryRemoveAdvisor<TEntity>
    where TEntity : class
{
    public int Order => -100;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext ctx, IRepository<TEntity> repository, TEntity entity, MutationOptions options, CancellationToken ct
    ) {
        var name = entity switch {
            SchemataUser user => user.DisplayName,
            SchemataRole role => role.DisplayName,
            _ => null,
        };
        return Task.FromResult(name == "Vetoed" || veto.Delete ? AdviseResult.Handle : AdviseResult.Continue);
    }
}

internal sealed class TestProvisioningDomainProvider : IScimProvisioningDomainProvider
{
    public Task<string> GetDomainAsync(ClaimsPrincipal principal, CancellationToken ct) {
        return Task.FromResult(principal.FindFirst("scim_domain")?.Value ?? "domain-a");
    }
}

internal sealed class DeniedProvisioningAuthorizer : IScimProvisioningAuthorizer
{
    public Task<bool> CanWriteAsync(ClaimsPrincipal principal, string resourceType, string operation, CancellationToken ct) {
        return Task.FromResult(false);
    }
}

internal sealed class FailingBindingAdvisor : IRepositoryAddAdvisor<ScimProvisioningBinding>, IRepositoryUpdateAdvisor<ScimProvisioningBinding>
{
    public int Order => 0;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext ctx,
        IRepository<ScimProvisioningBinding> repository,
        ScimProvisioningBinding entity,
        MutationOptions options,
        CancellationToken ct
    ) {
        if (string.Equals(entity.ExternalId, "fail-binding", StringComparison.Ordinal)) {
            throw new InvalidOperationException("The binding write failed.");
        }

        return Task.FromResult(AdviseResult.Continue);
    }
}

internal sealed class PrivilegeDeniedProvisioningAuthorizer : IScimProvisioningAuthorizer
{
    public Task<bool> CanWriteAsync(ClaimsPrincipal principal, string resourceType, string operation, CancellationToken ct) {
        return Task.FromResult(!(string.Equals(resourceType, "Group", StringComparison.Ordinal)
            && string.Equals(operation, "create", StringComparison.Ordinal)));
    }
}


internal sealed class FailingSecondMembershipAdvisor : IRepositoryAddAdvisor<SchemataUserRole>
{
    private int _writes;

    public int Order => 0;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext ctx,
        IRepository<SchemataUserRole> repository,
        SchemataUserRole entity,
        MutationOptions options,
        CancellationToken ct
    ) {
        _writes++;
        if (_writes == 2) {
            throw new InvalidOperationException("The second membership write failed.");
        }

        return Task.FromResult(AdviseResult.Continue);
    }
}
