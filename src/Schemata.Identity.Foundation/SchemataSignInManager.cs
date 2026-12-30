using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Advice;
using Schemata.Identity.Skeleton;
using Schemata.Identity.Skeleton.Advisors;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Identity.Skeleton.Models;
using Schemata.Identity.Skeleton.Services;
using Schemata.Validation.Skeleton;

namespace Schemata.Identity.Foundation;

/// <summary>Runs platform credential verification before Schemata login policy and returns a <see cref="SignInDecision" /> for the originating host.</summary>
/// <typeparam name="TUser">The identity user type.</typeparam>
public class SchemataSignInManager<TUser> : SignInManager<TUser>
    where TUser : SchemataUser, new()
{
    private readonly SchemataUserManager<TUser> _users;
    private readonly IHttpContextAccessor       _accessor;
    private readonly IUserAliasResolver         _aliases;
    private readonly TimeProvider               _time;

    private readonly AsyncLocal<(bool Active, string? UserId)> _rememberedTwoFactor = new();

    /// <summary>Initializes a new instance of <see cref="SchemataSignInManager{TUser}" />.</summary>
    public SchemataSignInManager(
        SchemataUserManager<TUser>         users,
        IHttpContextAccessor               accessor,
        IUserClaimsPrincipalFactory<TUser> claims,
        IOptions<IdentityOptions>          options,
        ILogger<SignInManager<TUser>>      logger,
        IAuthenticationSchemeProvider      schemes,
        IUserConfirmation<TUser>           confirmation,
        IUserAliasResolver                 aliases,
        TimeProvider?                      time = null
    ) : base(users, accessor, claims, options, logger, schemes, confirmation) {
        _users    = users;
        _accessor = accessor;
        _aliases  = aliases;
        _time     = time ?? TimeProvider.System;
    }

    /// <summary>
    ///     Authenticates the supplied credentials and returns a <see cref="SignInDecision" />
    ///     without writing browser cookies or bearer responses directly on the executing host.
    /// </summary>
    public async Task<SignInDecision> LoginAsync(
        LoginRequest      request,
        ClaimsPrincipal   principal,
        AdviceContext     context,
        CancellationToken ct                        = default,
        string?           rememberedTwoFactorUserId = null
    ) {
        ct.ThrowIfCancellationRequested();
        var previous = _rememberedTwoFactor.Value;
        _rememberedTwoFactor.Value = (true, rememberedTwoFactorUserId);
        try {
            return await LoginCoreAsync(request, principal, context, ct, rememberedTwoFactorUserId);
        } finally {
            _rememberedTwoFactor.Value = previous;
        }
    }

    private async Task<SignInDecision> LoginCoreAsync(
        LoginRequest      request,
        ClaimsPrincipal   principal,
        AdviceContext     context,
        CancellationToken ct,
        string?           rememberedTwoFactorUserId
    ) {
        var execution = new IdentityOperationExecution<IdentityResult<ClaimsPrincipal>> {
            Operation = IdentityOperation.Login,
            Principal = principal,
        };
        var handled = await HandledResponseRunner.RunAsync(
            execution,
            () => Advisor.For<IIdentityRequestAdvisor<LoginRequest, IdentityResult<ClaimsPrincipal>>>()
                         .RunAsync(context, request, execution, ct),
            static () => new PermissionDeniedException());
        if (handled is not null) {
            return SignInDecision.From(handled, request.UseCookies == true);
        }

        await ValidationHelper.ValidateAsync(context, request, Operations.Authenticate, ct);
        var selected = _aliases.ResolveLogin(request);
        var user = selected.Type switch {
            UserAliasType.UserName    => await _users.FindByNameAsync(selected.Value),
            UserAliasType.Email       => await _users.FindByEmailAsync(selected.Value),
            UserAliasType.PhoneNumber => await _users.FindByPhoneAsync(selected.Value),
            var _                     => null,
        };
        if (user is null) {
            throw new UnauthenticatedException();
        }

        var check = await CheckPasswordSignInAsync(user, request.Password, true);
        if (!check.Succeeded) {
            throw new UnauthenticatedException();
        }

        var (pendingUserId, multifactor, otp, clearSecondFactor) =
            await VerifySecondFactorAsync(user, request, rememberedTwoFactorUserId);
        if (pendingUserId is not null) {
            return new SignInDecision(IdentityStatus.Challenge, null, pendingUserId, false, false);
        }

        // Discard a response set by a request advisor that allowed the pipeline to continue.
        execution.ClearResponse();
        IdentityResult<ClaimsPrincipal>? handledLogin;
        try {
            handledLogin = await HandledResponseRunner.RunAsync(
                execution,
                () => Advisor.For<IIdentityLoginAdvisor>().RunAsync(context, user, request, execution, ct),
                static () => new PermissionDeniedException());
        } catch (SchemataException ex) when (clearSecondFactor) {
            throw new LoginCleanupException(ex);
        }

        if (handledLogin is not null) {
            return SignInDecision.From(handledLogin, request.UseCookies == true, clearSecondFactor);
        }

        var issued = await CreateUserPrincipalAsync(user);
        AuthenticationClaims.Stamp(issued, request.AcrValues, multifactor, _time, otp);
        return new SignInDecision(IdentityStatus.Success, issued, null, clearSecondFactor, request.UseCookies == true);
    }

    /// <inheritdoc />
    public override async Task<bool> IsTwoFactorClientRememberedAsync(TUser user) {
        var remembered = _rememberedTwoFactor.Value;
        if (remembered.Active) {
            return !string.IsNullOrEmpty(remembered.UserId)
                && string.Equals(remembered.UserId, await UserManager.GetUserIdAsync(user), StringComparison.Ordinal);
        }

        return _accessor.HttpContext is not null && await base.IsTwoFactorClientRememberedAsync(user);
    }

    /// <inheritdoc />
    public override async Task<bool> CanSignInAsync(TUser user) {
        var ct = _accessor.HttpContext?.RequestAborted ?? CancellationToken.None;
        return await _users.IsAdministrativelyActiveAsync(user, ct) && await base.CanSignInAsync(user);
    }

    private async Task<(string? PendingUserId, bool Multifactor, bool Otp, bool ClearSecondFactor)> VerifySecondFactorAsync(
        TUser        user,
        LoginRequest request,
        string?      rememberedTwoFactorUserId
    ) {
        if (!_users.SupportsUserTwoFactor
         || !await _users.GetTwoFactorEnabledAsync(user)
         || (await _users.GetValidTwoFactorProvidersAsync(user)).Count == 0) {
            return (null, false, false, false);
        }

        var userId = await _users.GetUserIdAsync(user);
        if (!string.IsNullOrEmpty(rememberedTwoFactorUserId)
         && string.Equals(rememberedTwoFactorUserId, userId, StringComparison.Ordinal)) {
            return (null, false, false, false);
        }

        bool otp;
        if (!string.IsNullOrWhiteSpace(request.TwoFactorCode)) {
            if (!await _users.VerifyTwoFactorTokenAsync(user, Options.Tokens.AuthenticatorTokenProvider, request.TwoFactorCode)) {
                if (_users.SupportsUserLockout) {
                    await _users.AccessFailedAsync(user);
                }

                throw new UnauthenticatedException();
            }

            otp = true;
        } else if (!string.IsNullOrWhiteSpace(request.TwoFactorRecoveryCode)) {
            var redeemed = await _users.RedeemTwoFactorRecoveryCodeAsync(user, request.TwoFactorRecoveryCode);
            if (!redeemed.Succeeded) {
                throw new UnauthenticatedException();
            }

            otp = false;
        } else {
            return (userId, false, false, false);
        }

        if (_users.SupportsUserLockout && await _users.ResetAccessFailedCountAsync(user) is { Succeeded: false }) {
            throw new UnauthenticatedException();
        }

        return (null, true, otp, true);
    }
}
