using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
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

/// <summary>Runs platform credential verification before Schemata login policy and credential issuance.</summary>
/// <typeparam name="TUser">The identity user type.</typeparam>
public class SchemataSignInManager<TUser> : SignInManager<TUser>
    where TUser : SchemataUser, new()
{
    private readonly SchemataUserManager<TUser>       _users;
    private readonly IHttpContextAccessor             _accessor;
    private readonly IAuthenticationSchemeProvider    _schemes;
    private readonly IUserAliasResolver               _aliases;
    private readonly IEnumerable<IHostSignInObserver> _observers;
    private readonly TimeProvider                     _time;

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
        IEnumerable<IHostSignInObserver>   observers,
        TimeProvider?                      time = null
    ) : base(users, accessor, claims, options, logger, schemes, confirmation) {
        _users     = users;
        _accessor  = accessor;
        _schemes   = schemes;
        _aliases   = aliases;
        _observers = observers;
        _time      = time ?? TimeProvider.System;
    }

    /// <summary>Authenticates the supplied credentials and writes the selected sign-in response.</summary>
    public async Task<IdentityResult<Unit>> LoginAsync(
        LoginRequest      request,
        ClaimsPrincipal   principal,
        AdviceContext     context,
        CancellationToken ct = default
    ) {
        ct.ThrowIfCancellationRequested();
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
            return await CompleteAsync(handled, request, principal, ct);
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

        var (pending, multifactor, otp) = await VerifySecondFactorAsync(user, request);
        if (pending) {
            return IdentityResult<Unit>.Challenge();
        }

        // The login stage starts with no handled response: a request-stage write that continued
        // must not stand in for this stage's result.
        execution.ClearResponse();

        var handledLogin = await HandledResponseRunner.RunAsync(
            execution,
            () => Advisor.For<IIdentityLoginAdvisor>().RunAsync(context, user, request, execution, ct),
            static () => new PermissionDeniedException());
        if (handledLogin is not null) {
            return await CompleteAsync(handledLogin, request, principal, ct);
        }

        var issued = await CreateUserPrincipalAsync(user);
        AuthenticationClaims.Stamp(issued, request.AcrValues, multifactor, _time, otp);
        return await CompleteAsync(IdentityResult<ClaimsPrincipal>.Success(issued), request, principal, ct);
    }

    /// <inheritdoc />
    protected override async Task<SignInResult?> PreSignInCheck(TUser user) {
        var result = await base.PreSignInCheck(user);
        if (result is not null) {
            return result;
        }

        var ct = _accessor.HttpContext?.RequestAborted ?? CancellationToken.None;
        return await _users.IsAdministrativelyActiveAsync(user, ct) ? null : SignInResult.NotAllowed;
    }

    private async Task<(bool Pending, bool Multifactor, bool Otp)> VerifySecondFactorAsync(TUser user, LoginRequest request) {
        if (!await IsTwoFactorEnabledAsync(user) || await IsTwoFactorClientRememberedAsync(user)) {
            return (false, false, false);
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
            if (await _schemes.GetSchemeAsync(IdentityConstants.TwoFactorUserIdScheme) is not null) {
                var userId  = await _users.GetUserIdAsync(user);
                var pending = new ClaimsIdentity(IdentityConstants.TwoFactorUserIdScheme);
                pending.AddClaim(new(ClaimTypes.Name, userId));
                await Context.SignInAsync(IdentityConstants.TwoFactorUserIdScheme, new ClaimsPrincipal(pending));
            }

            return (true, false, false);
        }

        if (_users.SupportsUserLockout && await _users.ResetAccessFailedCountAsync(user) is { Succeeded: false }) {
            throw new UnauthenticatedException();
        }

        if (await _schemes.GetSchemeAsync(IdentityConstants.ExternalScheme) is not null) {
            await Context.SignOutAsync(IdentityConstants.ExternalScheme);
        }

        if (await _schemes.GetSchemeAsync(IdentityConstants.TwoFactorUserIdScheme) is not null) {
            await Context.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
        }

        return (false, true, otp);
    }

    private async Task<IdentityResult<Unit>> CompleteAsync(
        IdentityResult<ClaimsPrincipal> result,
        LoginRequest                    request,
        ClaimsPrincipal                 incoming,
        CancellationToken               ct
    ) {
        if (result.Status == IdentityStatus.Challenge) {
            return IdentityResult<Unit>.Challenge();
        }

        var principal = result.Data ?? throw new InvalidOperationException("Successful login requires a principal.");
        foreach (var observer in _observers) {
            await observer.OnSigningInAsync(principal, incoming, ct);
        }

        var http = Context;
        if (request.UseCookies == true) {
            await http.SignInAsync(Schemes(http).ApplicationScheme, principal);
        }

        http.User = principal;
        await http.SignInAsync(Schemes(http).BearerScheme, principal);
        return IdentityResult<Unit>.Success(Unit.Value);
    }

    // The executing request scope decides the profile: a host scope reads the global Identity
    // constants, a tenant scope reads the tenant options naming its UseCookie/bearer schemes.
    private static SchemataIdentityOptions Schemes(HttpContext http) {
        return http.RequestServices.GetRequiredService<IOptions<SchemataIdentityOptions>>().Value;
    }
}
