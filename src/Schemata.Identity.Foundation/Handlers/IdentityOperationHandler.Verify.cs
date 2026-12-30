using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Advice;
using Schemata.Identity.Skeleton;
using Schemata.Identity.Skeleton.Advisors;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Models;

namespace Schemata.Identity.Foundation.Handlers;

internal sealed partial class IdentityOperationHandler<TUser>
    where TUser : SchemataUser, new()
{
    /// <summary>Confirms an email address or phone number with a confirmation code.</summary>
    public async Task<IdentityResult<Unit>> ConfirmAsync(
        ConfirmRequest    request,
        ClaimsPrincipal   principal,
        AdviceContext     context,
        CancellationToken ct = default
    ) {

        var execution = new IdentityOperationExecution<IdentityResult<Unit>> {
            Operation = IdentityOperation.Confirm,
            Principal = principal,
        };

        var handled = await RunStageAsync(
            execution,
            () => Advisor.For<IIdentityRequestAdvisor<ConfirmRequest, IdentityResult<Unit>>>()
                         .RunAsync(context, request, execution, ct));
        if (handled is not null) {
            return handled;
        }

        var signedIn = principal.Identity is ClaimsIdentity { IsAuthenticated: true };
        var found = signedIn
            ? await _users.GetUserAsync(principal)
            : await GetUserAsync(request.EmailAddress, request.PhoneNumber);
        if (found is null) {
            throw new NoContentException();
        }

        var result = signedIn
            ? request switch {
                var _ when !string.IsNullOrWhiteSpace(request.EmailAddress) => await _users.ChangeEmailAsync(found, request.EmailAddress, request.Code),
                var _ when !string.IsNullOrWhiteSpace(request.PhoneNumber) => await _users.ChangePhoneNumberAsync(found, request.PhoneNumber, request.Code),
                var _ => null,
            }
            : await ConfirmCurrentContactAsync(found, request);

        if (result is not { Succeeded: true }) {
            throw new NoContentException();
        }

        handled = await RunStageAsync(
            execution,
            () => Advisor.For<IIdentityRecoveryAdvisor>()
                         .RunAsync(context, found, IdentityOperation.Confirm, execution, ct));
        if (handled is not null) {
            return handled;
        }

        return IdentityResult<Unit>.Success(null);
    }

    private async Task<IdentityResult?> ConfirmCurrentContactAsync(TUser user, ConfirmRequest request) {
        if (!string.IsNullOrWhiteSpace(request.EmailAddress)) {
            var purpose = UserManager<TUser>.GetChangeEmailTokenPurpose(request.EmailAddress);
            if (user.EmailConfirmed
             || !await _users.VerifyUserTokenAsync(user, _users.Options.Tokens.ChangeEmailTokenProvider, purpose, request.Code)) {
                return null;
            }

            user.EmailConfirmed = true;
        } else if (!string.IsNullOrWhiteSpace(request.PhoneNumber)) {
            if (user.PhoneNumberConfirmed || !await _users.VerifyChangePhoneNumberTokenAsync(user, request.Code, request.PhoneNumber)) {
                return null;
            }

            user.PhoneNumberConfirmed = true;
        } else {
            return null;
        }

        // Updating only the confirmation state keeps the other contact's outstanding code valid.
        return await _users.UpdateAsync(user);
    }

    /// <summary>Sends an account-confirmation code to a contact address.</summary>
    public async Task<IdentityResult<Unit>> CodeAsync(
        ForgetRequest     request,
        ClaimsPrincipal   principal,
        AdviceContext     context,
        CancellationToken ct = default
    ) {

        var execution = new IdentityOperationExecution<IdentityResult<Unit>> {
            Operation = IdentityOperation.Code,
            Principal = principal,
        };

        var handled = await RunStageAsync(
            execution,
            () => Advisor.For<IIdentityRequestAdvisor<ForgetRequest, IdentityResult<Unit>>>()
                         .RunAsync(context, request, execution, ct));
        if (handled is not null) {
            return handled;
        }

        var found = await GetUserAsync(request.EmailAddress, request.PhoneNumber);
        if (found is null) {
            throw new NoContentException();
        }

        await SendConfirmationCodeAsync(found, request.EmailAddress, request.PhoneNumber);

        return IdentityResult<Unit>.Success(null);
    }
}
