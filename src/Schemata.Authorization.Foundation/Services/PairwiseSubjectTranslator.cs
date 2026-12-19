using System;
using System.Data;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Abstractions;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Entities;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Common.Errors;
using Schemata.Entity.Repository;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Services;

/// <summary>
///     Default <see cref="IPairwiseSubjectTranslator" /> backed by a persistent
///     <see cref="SchemataSubjectMapping" /> repository.
/// </summary>
/// <remarks>
///     <para>
///         Forward (<see cref="ToPairwiseAsync" />) and the
///         <see cref="EnsureMappingAsync" /> seed (called from
///         <c>AdviceClaimsPairwise</c>) both write a row in
///         <c>SchemataSubjectMappings</c> the first time an
///         <c>(application, canonical_subject, sector)</c> tuple is seen, then return the stored
///         value for that sector. Serializable transactions protect forward and reverse mappings
///         during concurrent token issuance.
///     </para>
///     <para>
///     Reverse (<see cref="ToCanonicalAsync" />) is a single index-shaped query on
///     the <c>(application, pairwise_subject)</c> ordinary index, so user-facing
///         resource handlers reverse a pairwise <c>sub</c> in O(1) database lookups
///         regardless of process lifetime or node identity. A row is missing only when
///         the value never went through OIDC issuance on any node sharing this database,
///         in which case the method returns <see langword="null" />.
///     </para>
/// </remarks>
/// <typeparam name="TApp">The configured application entity type.</typeparam>
/// <typeparam name="TSubjectMapping">The configured pairwise subject-mapping entity type.</typeparam>
public sealed class PairwiseSubjectTranslator<TApp, TSubjectMapping> : IPairwiseSubjectTranslator
    where TApp : SchemataApplication, new()
    where TSubjectMapping : SchemataSubjectMapping, new()
{
    private readonly IApplicationManager<TApp>               _apps;
    private readonly IRepository<TSubjectMapping>            _mappings;
    private readonly IResourceMutation<TSubjectMapping>      _mutation;
    private readonly IServiceProvider                        _services;
    private readonly ISubjectIdentifierService               _subjects;

    public PairwiseSubjectTranslator(
        IApplicationManager<TApp>            apps,
        ISubjectIdentifierService            subjects,
        IRepository<TSubjectMapping>         mappings,
        IResourceMutation<TSubjectMapping>   mutation,
        IServiceProvider                     services
    ) {
        _apps     = apps;
        _subjects = subjects;
        _mappings = mappings;
        _mutation = mutation;
        _services = services;
    }

    #region IPairwiseSubjectTranslator Members

    public async Task<string?> ToCanonicalAsync(
        string?           subject,
        ClaimsPrincipal?  caller,
        CancellationToken ct = default) {
        if (string.IsNullOrWhiteSpace(subject)) {
            return subject;
        }

        var application = await ResolveCallerApplicationAsync(caller, ct);
        if (application is null) {
            return subject;
        }

        // A stored mapping resolves from the row alone: the projection was issued while the
        // application still carried its sector metadata, which a later replace may have
        // cleared. Only an unissued value needs the owner's classification.
        var key     = application.CanonicalName;
        var mapping = await _mappings.FirstOrDefaultAsync(
                          q => q.Where(m => m.Application == key && m.PairwiseSubject == subject),
                          ct);
        if (mapping is not null) {
            return mapping.Subject;
        }

        var options = _services.GetService<IOptions<SchemataAuthorizationOptions>>()?.Value;
        return PairwiseSubjectPolicy.UsesPairwise(application.SubjectType, options) ? null : subject;
    }

    public async Task<string?> ToPairwiseAsync(
        string?           subject,
        ClaimsPrincipal?  caller,
        CancellationToken ct = default) {
        if (string.IsNullOrWhiteSpace(subject)) {
            return subject;
        }

        var application = await ResolveCallerApplicationAsync(caller, ct);
        if (application is null) {
            return subject;
        }

        return await EnsureMappingAsync(application, subject, ct);
    }

    #endregion

    /// <summary>
    ///     Returns the pairwise subject in <paramref name="application" />'s current sector,
    ///     persisting the canonical association before a new value can be issued.
    /// </summary>
    /// <param name="application">The OAuth application the pairwise hash is bound to.</param>
    /// <param name="subject">The canonical subject the hash projects from.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<string> EnsureMappingAsync(
        SchemataApplication application,
        string              subject,
        CancellationToken   ct = default) {
        var pairwise = _subjects.Resolve(subject, application);
        if (string.Equals(pairwise, subject, StringComparison.Ordinal)) return subject;

        var key = application.CanonicalName;
        if (string.IsNullOrWhiteSpace(key)) {
            throw new InvalidOperationException(
                $"Application '{application.Name ?? application.ClientId}' has no canonical name; "
              + "pairwise subject mapping requires a fully resolved resource name.");
        }
        var sector = SubjectIdentifierService.GetSector(application);
        if (await FindMappingAsync(_mappings, key, subject, sector, ct) is { PairwiseSubject: { Length: > 0 } projected }) {
            return projected;
        }

        try {
            await using var mappings = _services.GetRequiredService<IRepository<TSubjectMapping>>();
            await using var transaction = mappings.Begin(IsolationLevel.Serializable);
            var existing = await FindMappingAsync(mappings, key, subject, sector, ct);
            if (existing is { PairwiseSubject: { Length: > 0 } stored }) return stored;

            if (existing is not null) {
                var reverse = await mappings.FirstOrDefaultAsync(
                    q => q.Where(m => m.Application == key && m.PairwiseSubject == pairwise && m.Uid != existing.Uid), ct);
                if (reverse is not null) {
                    throw SchemataResourceErrors.AlreadyExists<TSubjectMapping>(reverse.CanonicalName);
                }

                // An incomplete stored mapping is repaired through the mapping owner, so reverse
                // lookups resolve the same value forward issuance returns.
                existing.PairwiseSubject = pairwise;
                if (await _mutation.UpdateAsync(existing, transaction, Operations.Update, ct) != MutationResult.Applied) {
                    throw SchemataResourceErrors.Aborted<TSubjectMapping>(existing.CanonicalName);
                }
                await _apps.EnlistPublicationAsync(transaction, key, ct);
                await transaction.CommitAsync(ct);
                return pairwise;
            }

            var collision = await mappings.FirstOrDefaultAsync(
                q => q.Where(m => m.Application == key && m.PairwiseSubject == pairwise), ct);
            if (collision is not null) {
                throw SchemataResourceErrors.AlreadyExists<TSubjectMapping>(collision.CanonicalName);
            }

            var mapping = new TSubjectMapping {
                Application     = key,
                Subject         = subject,
                PairwiseSubject = pairwise,
                SectorHost      = sector,
            };
            if (await _mutation.CreateAsync(mapping, transaction, ct) != MutationResult.Applied) {
                throw SchemataResourceErrors.Aborted<TSubjectMapping>(mapping.CanonicalName);
            }
            await _apps.EnlistPublicationAsync(transaction, key, ct);
            await transaction.CommitAsync(ct);

            return pairwise;
        } catch (AlreadyExistsException) {
            var winner = await FindMappingAsync(_mappings, key, subject, sector, ct);
            if (winner is { PairwiseSubject: { Length: > 0 } persisted }) {
                return persisted;
            }

            throw;
        }
    }

    private static ValueTask<TSubjectMapping?> FindMappingAsync(
        IRepository<TSubjectMapping> repository, string application, string subject, string sector, CancellationToken ct
    ) {
        return repository.FirstOrDefaultAsync(
            q => q.Where(m => m.Application == application && m.Subject == subject && m.SectorHost == sector), ct);
    }

    private async Task<SchemataApplication?> ResolveCallerApplicationAsync(ClaimsPrincipal? caller, CancellationToken ct) {
        var client = caller?.FindFirstValue(Claims.ClientId);
        if (string.IsNullOrWhiteSpace(client)) {
            return null;
        }

        return await _apps.FindByClientIdAsync(client, ct);
    }
}
