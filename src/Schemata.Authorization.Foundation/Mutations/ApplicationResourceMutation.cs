using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Common.Errors;
using Schemata.Entity.Repository;
using Schemata.Security.Skeleton.Entities;

namespace Schemata.Authorization.Foundation.Mutations;

/// <summary>
///     The application resource mutation owner shared by the application manager and the resource
///     entry. Deleting an application — or persisting one whose <see cref="ISoftDelete.DeleteTime" />
///     is set — physically removes its canonical-reference security materials, authorization grants,
///     pairwise mappings, and tokens (including session participants and inactive rows) inside the
///     same unit of work. Shared issuer keys, users, OP sessions, refresh-family markers, and other
///     applications survive.
/// </summary>
/// <typeparam name="TApplication">The application entity type.</typeparam>
/// <typeparam name="TAuthorization">The configured consent entity type included in cleanup.</typeparam>
/// <typeparam name="TSubjectMapping">The configured pairwise subject-mapping entity type included in cleanup.</typeparam>
/// <typeparam name="TSecurity">The configured security entity type included in cleanup.</typeparam>
/// <typeparam name="TToken">The configured token entity type included in cleanup.</typeparam>
public class ApplicationResourceMutation<TApplication, TAuthorization, TSubjectMapping, TSecurity, TToken> : ResourceMutation<TApplication>
    where TApplication : SchemataApplication, new()
    where TAuthorization : SchemataAuthorization, new()
    where TSubjectMapping : SchemataSubjectMapping, new()
    where TSecurity : SchemataSecurity, new()
    where TToken : SchemataToken, new()
{
    /// <summary>
    ///     Initializes the owner over the scoped service provider used to resolve dependent
    ///     repositories and resource mutations during cleanup.
    /// </summary>
    /// <param name="services">The scoped service provider.</param>
    public ApplicationResourceMutation(IServiceProvider services) : base(services) { }

    public override IsolationLevel? GetIsolationLevel(Operations operation) {
        return operation == Operations.Create ? null : IsolationLevel.Serializable;
    }

    /// <inheritdoc />
    public override async Task<AdviseResult> ValidateAsync(TApplication entity, Operations operation, CancellationToken ct = default) {
        var result = await base.ValidateAsync(entity, operation, ct);
        if (result == AdviseResult.Continue && operation != Operations.Create) {
            GetUpdateCleanupName(entity);
        }

        return result;
    }

    /// <summary>
    ///     Stages the update first; when it applied and persists a soft deletion, the dependent
    ///     cleanup stages in the same unit of work. A blocked or no-write primary leaves every
    ///     dependent untouched, and a failing cleanup rolls the primary back with it.
    /// </summary>
    protected override async Task<MutationResult> StageUpdateAsync(
        IRepository<TApplication> repository,
        TApplication              entity,
        IUnitOfWork               transaction,
        Operations                operation,
        CancellationToken         ct
    ) {
        var result = await base.StageUpdateAsync(repository, entity, transaction, operation, ct);
        if (result == MutationResult.Applied && GetUpdateCleanupName(entity) is { } name) {
            await DeleteDependentsAsync(entity, name, transaction, ct);
        }

        return result;
    }

    /// <summary>
    ///     Stages the application removal first, then the dependent cleanup when the removal
    ///     applied. Grant rows delete physically (<see cref="Operations.Expunge" />) so the cleanup
    ///     matches the manager's soft-delete-suppressed removal. A blocked removal leaves every
    ///     dependent untouched, and a failing cleanup rolls the removal back with it.
    /// </summary>
    protected override async Task<MutationResult> StageDeleteAsync(
        IRepository<TApplication> repository,
        TApplication              entity,
        IUnitOfWork               transaction,
        Operations                operation,
        CancellationToken         ct
    ) {
        var result = await base.StageDeleteAsync(repository, entity, transaction, operation, ct);
        if (result == MutationResult.Applied) {
            await DeleteDependentsAsync(entity, RequireCleanupName(entity), transaction, ct);
        }

        return result;
    }

    private static string? GetUpdateCleanupName(TApplication entity) =>
        entity is ISoftDelete { DeleteTime: not null } ? RequireCleanupName(entity) : null;

    private static string RequireCleanupName(TApplication entity) =>
        entity.CanonicalName is { } name && !string.IsNullOrWhiteSpace(name)
            ? name
            : throw new InvalidOperationException("Application cleanup requires its canonical name.");

    private async Task DeleteDependentsAsync(TApplication application, string name, IUnitOfWork transaction, CancellationToken ct) {
        var authorizations = Services.GetRequiredService<IRepository<TAuthorization>>();
        authorizations.Join(transaction);

        var grants = await authorizations.ListAsync(
                                        q => q.Where(a => a.Application == name), ct,
                                        new QueryOptions(IgnoreSoftDelete: true, IgnoreOwner: true))
                                    .ToListAsync(ct);

        var grantNames = grants.Select(a => a.CanonicalName).Where(n => n != null).ToArray();

        var tokens = Services.GetRequiredService<IRepository<TToken>>();
        tokens.Join(transaction);
        var credentials = await tokens.ListAsync(
                                      q => q.Where(t => t.Application == name
                                                     || t.Parent == name
                                                     || grantNames.Contains(t.Authorization)),
                                      ct)
                                  .ToListAsync(ct);

        var securities = Services.GetRequiredService<IRepository<TSecurity>>();
        securities.Join(transaction);
        var materials = await securities.ListAsync(q => q.Where(s => s.Parent == name), ct).ToListAsync(ct);

        var mappings = Services.GetService<IRepository<TSubjectMapping>>();
        List<TSubjectMapping>? pairs = null;
        if (mappings is not null) {
            mappings.Join(transaction);
            pairs = await mappings.ListAsync(q => q.Where(m => m.Application == name), ct).ToListAsync(ct);
        }

        var tokenMutation = Services.GetRequiredService<IResourceMutation<TToken>>();
        foreach (var credential in credentials) {
            RequireRemoved<TToken>(await tokenMutation.DeleteAsync(credential, transaction, Operations.Delete, ct), name);
        }

        var securityMutation = Services.GetRequiredService<IResourceMutation<TSecurity>>();
        foreach (var material in materials) {
            RequireRemoved<TSecurity>(await securityMutation.DeleteAsync(material, transaction, Operations.Delete, ct), name);
        }

        var authorizationMutation = Services.GetRequiredService<IResourceMutation<TAuthorization>>();
        foreach (var grant in grants) {
            RequireRemoved<TAuthorization>(await authorizationMutation.DeleteAsync(grant, transaction, Operations.Expunge, ct), name);
        }

        if (pairs is not null) {
            var mappingMutation = Services.GetRequiredService<IResourceMutation<TSubjectMapping>>();
            foreach (var pair in pairs) {
                RequireRemoved<TSubjectMapping>(await mappingMutation.DeleteAsync(pair, transaction, Operations.Delete, ct), name);
            }
        }

        foreach (var cleanup in Services.GetServices<IApplicationDeletion<TApplication>>()) {
            await cleanup.StageAsync(application, transaction, ct);
        }
    }

    private static void RequireRemoved<TDependent>(MutationResult result, string name) {
        if (result != MutationResult.Applied) {
            throw SchemataResourceErrors.PreconditionFailed<TDependent>(name,
                description: "A blocked dependent removal vetoes the deletion.");
        }
    }
}
