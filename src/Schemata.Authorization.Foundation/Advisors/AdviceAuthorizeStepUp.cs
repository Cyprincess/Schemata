using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Skeleton.Services;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Advisors;

/// <summary>Order constants and resource-requirement evaluation for <see cref="AdviceAuthorizeStepUp{TApp}" />.</summary>
public static class AdviceAuthorizeStepUp
{
    /// <summary>The default advisor ordering value, placed after prompt validation and before consent/auto-approval.</summary>
    public const int DefaultOrder = AdviceAuthorizePrompt.DefaultOrder + 5_000_000;

    internal sealed record EvaluatedRequirements(
        IReadOnlyList<ResourceAuthenticationRequirement> Requirements,
        ResourceAuthenticationRequirement                Merged
    )
    {
        internal bool IsSatisfiedBy(string? acr, long? authTime, DateTimeOffset now) {
            for (var i = 0; i < Requirements.Count; i++) {
                if (!Requirements[i].IsSatisfiedBy(acr, authTime, now)) {
                    return false;
                }
            }

            return true;
        }
    }

    internal static async Task<EvaluatedRequirements?> EvaluateAsync(
        IResourceAuthenticationRequirementProvider requirements,
        ClaimsPrincipal?                           principal,
        string?                                    clientId,
        IEnumerable<string>?                       resources,
        string?                                    defaultResource,
        string?                                    issuer,
        IReadOnlyList<string>                      requestedAcr,
        long?                                      maxAge,
        CancellationToken                          ct
    ) {
        var targets = ResolveTargets(resources, defaultResource, issuer);
        List<ResourceAuthenticationRequirement>? perResource = null;
        List<string>? acrValues = null;
        TimeSpan? mergedMaxAge = null;

        foreach (var target in targets) {
            var policyPrincipal = BuildPolicyPrincipal(principal, clientId);
            var requirement = await requirements.EvaluateAsync(
                new(policyPrincipal, target, requestedAcr, maxAge), ct);
            if (requirement is null) {
                continue;
            }

            perResource ??= [];
            perResource.Add(requirement);

            if (requirement.MaxAge is { } age) {
                var seconds = (long)age.TotalSeconds;
                if (seconds < 0 || age.TotalSeconds != seconds) {
                    throw new InvalidOperationException("Resource max_age must be a non-negative whole number of seconds.");
                }

                if (mergedMaxAge is null || age < mergedMaxAge.Value) {
                    mergedMaxAge = age;
                }
            }

            if (requirement.AcrValues.Count > 0) {
                acrValues ??= [];
                foreach (var acr in requirement.AcrValues) {
                    if (!acrValues.Contains(acr, StringComparer.Ordinal)) {
                        acrValues.Add(acr);
                    }
                }
            }
        }

        return perResource is { Count: > 0 }
            ? new EvaluatedRequirements(perResource, new ResourceAuthenticationRequirement(acrValues ?? [], mergedMaxAge))
            : null;
    }

    private static IReadOnlyList<string?> ResolveTargets(
        IEnumerable<string>? resources,
        string?              defaultResource,
        string?              issuer
    ) {
        if (resources is not null) {
            var list = resources.Where(static r => !string.IsNullOrWhiteSpace(r)).ToList();
            if (list.Count > 0) {
                return list;
            }
        }

        return [defaultResource ?? issuer];
    }

    private static ClaimsPrincipal BuildPolicyPrincipal(ClaimsPrincipal? principal, string? clientId) {
        var policyPrincipal = principal is null
            ? new ClaimsPrincipal(new ClaimsIdentity())
            : new ClaimsPrincipal(principal.Identities.Select(identity => identity.Clone()));
        if (!string.IsNullOrWhiteSpace(clientId)
         && policyPrincipal.Identity is ClaimsIdentity identity
         && policyPrincipal.FindFirst(Claims.ClientId) is null) {
            identity.AddClaim(new(Claims.ClientId, clientId));
        }

        return policyPrincipal;
    }
}

/// <summary>
///     Evaluates resource-driven step-up authentication requirements per
///     <seealso href="https://www.rfc-editor.org/rfc/rfc9470.html#section-2">
///         RFC 9470: OAuth 2.0 Step Up Authentication Challenge Protocol §§2-3
///     </seealso>
///     across all requested resource indicators and merges the effective <c>max_age</c> and <c>acr_values</c>.
/// </summary>
/// <typeparam name="TApp">The application entity type.</typeparam>
public sealed class AdviceAuthorizeStepUp<TApp>(
    IAuthenticationContextProvider?             contexts     = null,
    IOptions<SchemataAuthorizationOptions>?     options      = null,
    IResourceAuthenticationRequirementProvider? requirements = null,
    TimeProvider?                               time         = null
) : IAuthorizeAdvisor<TApp>
    where TApp : SchemataApplication
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    #region IAuthorizeAdvisor<TApp> Members

    public int Order => AdviceAuthorizeStepUp.DefaultOrder;

    public async Task<AdviseResult> AdviseAsync(
        AdviceContext          ctx,
        AuthorizeContext<TApp> authz,
        CancellationToken      ct = default
    ) {
        if (requirements is null || authz.Request is not { } request) {
            return AdviseResult.Continue;
        }


        long? requestedAge = null;
        if (!string.IsNullOrWhiteSpace(request.MaxAge)) {
            if (!long.TryParse(request.MaxAge, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) {
                throw Redirect(authz, OAuthErrors.InvalidRequest, AuthorizationResources.NOT_SUPPORTED);
            }
            requestedAge = parsed;
        }

        var requestedAcr = request.AcrValues?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        var evaluated = await AdviceAuthorizeStepUp.EvaluateAsync(
            requirements,
            authz.Principal,
            request.ClientId,
            request.Resource,
            options?.Value.DefaultResource,
            options?.Value.Issuer,
            requestedAcr,
            requestedAge,
            ct);
        if (evaluated is null) {
            return AdviseResult.Continue;
        }

        var authentication = await AuthenticationContextExtensions.ResolveAsync(
            authz.Principal,
            request.Authentication,
            request.OpSessionId,
            options?.Value.SessionIdClaimType ?? Claims.SessionId,
            contexts,
            ct);
        request.Authentication = authentication;
        if (evaluated.IsSatisfiedBy(authentication?.Acr, authentication?.AuthTime, _time.GetUtcNow())) {
            return AdviseResult.Continue;
        }

        if (request.Prompts.Contains(PromptValues.None)) {
            throw Redirect(authz, OAuthErrors.UnmetAuthenticationRequirements, AuthorizationResources.USER_AUTHENTICATION_REQUIRED);
        }

        var acrValues = requestedAcr.ToList();
        acrValues.AddRange(evaluated.Merged.AcrValues.Where(value => !acrValues.Contains(value, StringComparer.Ordinal)));
        if (acrValues.Count > 0) {
            request.AcrValues = string.Join(' ', acrValues);
            request.AcrValueTokens = new(acrValues, StringComparer.Ordinal);
        }

        if (evaluated.Merged.MaxAge is { } maxAge) {
            var seconds = (long)maxAge.TotalSeconds;
            if (requestedAge is not { } currentAge || seconds < currentAge) {
                request.MaxAge = seconds.ToString(CultureInfo.InvariantCulture);
            }
        }

        authz.RequireReauthentication = true;
        return AdviseResult.Continue;
    }

    #endregion

    private static OAuthException Redirect(AuthorizeContext<TApp> authz, string error, string resourceKey) {
        return new(error, resourceKey) {
            RedirectUri  = authz.Request?.RedirectUri,
            State        = authz.Request?.State,
            ResponseMode = authz.ResponseMode,
        };
    }
}
