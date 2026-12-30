using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Services;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Advisors;

internal sealed class AdviceAuthorizeSessionState<TApp>(
    IOpSessionService      sessions,
    SessionStateFormulator formul
) : IAuthorizeAdvisor<TApp>
    where TApp : SchemataApplication
{
    public int Order => AdviceAuthorizeGrantProfile.DefaultOrder + 1_000;

    public async Task<AdviseResult> AdviseAsync(
        AdviceContext          ctx,
        AuthorizeContext<TApp> authz,
        CancellationToken      ct = default
    ) {
        if (authz is not {
                Browser: { Mirror: { } mirror } browser,
                Request: { GrantProfile: GrantProfiles.OpenIdConnect } request,
                Application: { } client,
            }
         || SessionStateFormulator.OriginOf(request.RedirectUri) is not { Length: > 0 } origin) {
            return AdviseResult.Continue;
        }

        var subject = authz.Principal?.FindFirst(IdentityClaims.Subject)?.Value;
        var sid     = await sessions.IssueAsync(authz.Principal, subject, ct, browser);
        if (!string.IsNullOrWhiteSpace(sid)) {
            request.OpSessionId      = sid;
            request.OpSessionSubject = subject;
        }

        // Success callbacks recompute the hash from the browser state after sign-in.
        var salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        request.SessionStateSalt = salt;
        authz.SessionState = formul.Build(client.ClientId ?? string.Empty, origin, mirror.GetOrCreateState(), salt);
        return AdviseResult.Continue;
    }
}
