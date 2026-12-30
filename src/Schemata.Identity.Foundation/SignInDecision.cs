using System;
using System.Security.Claims;
using Schemata.Identity.Skeleton;

namespace Schemata.Identity.Foundation;

/// <summary>
///     Login or registration outcome consumed by the
///     originating HTTP host to apply pending-factor cookies, temporary-scheme cleanup, observers,
///     application cookies, and bearer responses without requiring <c>HttpContext</c> on a worker.
/// </summary>
/// <param name="Status">Final authentication status (<see cref="IdentityStatus.Success" /> or <see cref="IdentityStatus.Challenge" />).</param>
/// <param name="Principal">Issued sign-in principal when <paramref name="Status" /> is <see cref="IdentityStatus.Success" />.</param>
/// <param name="PendingUserId">Verified user identifier requiring a second factor when pending two-factor authentication.</param>
/// <param name="ClearSecondFactor">Whether temporary external and pending two-factor schemes must be cleared by the HTTP host.</param>
/// <param name="UseCookies">Whether the HTTP host should issue an application cookie along with its bearer response.</param>
public sealed record SignInDecision(
    IdentityStatus   Status,
    ClaimsPrincipal? Principal,
    string?          PendingUserId,
    bool             ClearSecondFactor,
    bool             UseCookies
)
{
    internal static SignInDecision From(IdentityResult<ClaimsPrincipal> result, bool useCookies, bool clearSecondFactor = false) =>
        result.Status == IdentityStatus.Challenge
            ? new(IdentityStatus.Challenge, null, null, clearSecondFactor, false)
            : new(IdentityStatus.Success,
                result.Data ?? throw new InvalidOperationException("Successful sign-in requires a principal."),
                null, clearSecondFactor, useCookies);
}
