using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Advisors;

/// <summary>Order constants for <see cref="AdviceClaimsPairwise" />.</summary>
public static class AdviceClaimsPairwise
{
    /// <summary>The default advisor ordering value.</summary>
    public const int DefaultOrder = Orders.Max;
}

/// <summary>
///     Projects the <c>sub</c> claim to a pairwise identifier when the application uses a pairwise subject type,
///     per
///     <seealso href="https://openid.net/specs/openid-connect-core-1_0.html#SubjectIDTypes">
///         OpenID Connect Core 1.0 §8: Subject
///         Identifier Types
///     </seealso>
///     .
/// </summary>
/// <typeparam name="TApp">The application entity type.</typeparam>
/// <typeparam name="TSubjectMapping">The pairwise subject-mapping entity type.</typeparam>
/// <remarks>
///     Pairwise subject identifiers prevent correlation of users across different clients.
///     The projection is delegated to <see cref="ISubjectIdentifierService" /> and applied only when
///     the sectored identifier or subject type requires it.
/// </remarks>
/// <seealso cref="AdviceClaimsAudience" />
public sealed class AdviceClaimsPairwise<TApp, TSubjectMapping> : IClaimsAdvisor
    where TApp : SchemataApplication, new()
    where TSubjectMapping : SchemataSubjectMapping, new()
{
    private readonly IApplicationManager<TApp>                        _apps;
    private readonly PairwiseSubjectTranslator<TApp, TSubjectMapping> _translator;

    public AdviceClaimsPairwise(
        IApplicationManager<TApp>                        apps,
        PairwiseSubjectTranslator<TApp, TSubjectMapping> translator
    ) {
        _apps       = apps;
        _translator = translator;
    }

    #region IClaimsAdvisor Members

    public int Order => AdviceClaimsPairwise.DefaultOrder;

    public async Task<AdviseResult> AdviseAsync(AdviceContext ctx, List<Claim> claims, Schemata.Authorization.Skeleton.Models.AuthorizationClaimContext issuance, CancellationToken ct = default) {
        if (issuance.IssuedSubject is not null) {
            return AdviseResult.Continue;
        }

        var sub    = claims.FirstOrDefault(c => c.Type == IdentityClaims.Subject)?.Value;
        var client = claims.FirstOrDefault(c => c.Type == Claims.ClientId)?.Value;

        if (string.IsNullOrWhiteSpace(sub) || string.IsNullOrWhiteSpace(client)) {
            return AdviseResult.Continue;
        }

        var app = await _apps.FindByClientIdAsync(client, ct);
        if (app is null) {
            return AdviseResult.Continue;
        }

        // Persist + return the current sector's pairwise hash; non-pairwise applications
        // pass canonical through unchanged.
        var projected = await _translator.EnsureMappingAsync(app, sub, ct);
        if (projected == sub) {
            return AdviseResult.Continue;
        }

        for (var i = 0; i < claims.Count; i++) {
            if (claims[i] is not { Type: IdentityClaims.Subject } claim) {
                continue;
            }

            // The projection keeps the original claim's issuer, value type, and properties —
            // including consumer-selected destinations — and replaces only the value.
            var replacement = new Claim(claim.Type, projected, claim.ValueType, claim.Issuer, claim.OriginalIssuer);
            foreach (var property in claim.Properties) {
                replacement.Properties[property.Key] = property.Value;
            }

            claims[i] = replacement;
        }

        return AdviseResult.Continue;
    }

    #endregion
}
