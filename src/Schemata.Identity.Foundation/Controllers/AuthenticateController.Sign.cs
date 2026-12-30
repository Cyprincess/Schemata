using System;
using System.Runtime.ExceptionServices;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Identity.Foundation.Commands;
using Schemata.Identity.Skeleton;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Models;

namespace Schemata.Identity.Foundation.Controllers;

public sealed partial class AuthenticateController<TUser>
    where TUser : SchemataUser, new()
{
    /// <summary>Registers a user and signs in the created account.</summary>
    [HttpPost(nameof(Register))]
    public async Task<IActionResult> Register([FromBody] RegisterRequest request, CancellationToken ct) {
        var result = await dispatcher.SendAsync<RegisterUserRequest<TUser>, SignInDecision>(
            new(request, HttpContext.User), ct);
        return result switch {
            { Status: IdentityStatus.Success, Principal: { } issued } => await BearerSignInAsync(issued, result.UseCookies),
            { Status: IdentityStatus.Challenge } => Challenge(),
            _ => throw new NoContentException(),
        };
    }

    /// <summary>Authenticates a user and issues sign-in credentials on the originating HTTP host.</summary>
    [HttpPost(nameof(Login))]
    public async Task<IActionResult> Login([FromBody] LoginRequest request, CancellationToken ct) {
        var schemeProvider = schemes ?? HttpContext.RequestServices?.GetService<IAuthenticationSchemeProvider>();
        string? rememberedUserId = null;
        if (schemeProvider is not null
         && await schemeProvider.GetSchemeAsync(IdentityConstants.TwoFactorRememberMeScheme) is not null) {
            var remembered = await HttpContext.AuthenticateAsync(IdentityConstants.TwoFactorRememberMeScheme);
            if (remembered.Succeeded) {
                rememberedUserId = remembered.Principal?.FindFirstValue(ClaimTypes.Name);
            }
        }

        SignInDecision decision;
        try {
            decision = await dispatcher.SendAsync<LoginUserRequest<TUser>, SignInDecision>(
                new(request, HttpContext.User, rememberedUserId), ct);
        } catch (LoginCleanupException ex) {
            if (schemeProvider is not null) {
                var http = HttpContext;
                http.Response.OnStarting(() => ClearSecondFactorSchemesAsync(http, schemeProvider));
            }
            ExceptionDispatchInfo.Throw(ex.Error);
            throw;
        }

        if (decision.ClearSecondFactor && schemeProvider is not null) {
            await ClearSecondFactorSchemesAsync(HttpContext, schemeProvider);
        }

        if (decision.PendingUserId is { } userId
         && schemeProvider is not null
         && await schemeProvider.GetSchemeAsync(IdentityConstants.TwoFactorUserIdScheme) is not null) {
            var pending = new ClaimsIdentity(IdentityConstants.TwoFactorUserIdScheme);
            pending.AddClaim(new Claim(ClaimTypes.Name, userId));
            await HttpContext.SignInAsync(IdentityConstants.TwoFactorUserIdScheme, new ClaimsPrincipal(pending));
        }

        if (decision.Status == IdentityStatus.Challenge) {
            return Challenge();
        }

        if (decision is not { Status: IdentityStatus.Success, Principal: { } issued }) {
            throw new NoContentException();
        }

        return await BearerSignInAsync(issued, decision.UseCookies, updateUser: true);
    }

    /// <summary>Refreshes bearer credentials from a refresh token.</summary>
    [HttpPost(nameof(Refresh))]
    public async Task<IActionResult> Refresh([FromBody] RefreshRequest request, CancellationToken ct) {
        var protector = bearer.Get(identity.Value.BearerScheme).RefreshTokenProtector;
        if (protector is null) {
            throw new NotFoundException();
        }

        var ticket = protector.Unprotect(request.RefreshToken);
        var result = await dispatcher.SendAsync<RefreshUserRequest<TUser>, IdentityResult<ClaimsPrincipal>>(
            new(ticket, HttpContext.User), ct);
        return result.Status switch {
            IdentityStatus.Success when result.Data is { } signed => await BearerSignInAsync(signed, renewal: true),
            IdentityStatus.Challenge => Challenge(),
            var _                    => throw new NoContentException(),
        };
    }

    /// <summary>
    ///     Signs out the authenticated user. Observers run before the controller performs its
    ///     final scheme sign-outs and may clear tickets they own while ending session authority.
    ///     At most one observer may provide the rendered response. Conflicts and observer failures
    ///     stop the controller's remaining final sign-outs; completed observer effects remain.
    /// </summary>
    [Authorize]
    [HttpPost(nameof(SignOut))]
    public async Task<IActionResult> SignOut(CancellationToken ct) {
        HostSignOutResponse? response = null;
        foreach (var observer in observers) {
            var observed = await observer.OnSigningOutAsync(HttpContext.User, ct);
            if (observed is null) {
                continue;
            }

            if (response is not null) {
                throw new InvalidOperationException(
                    "Conflicting sign-out responses: at most one sign-out observer may supply a response.");
            }

            response = observed;
        }

        await HttpContext.SignOutAsync(identity.Value.ApplicationScheme);
        await HttpContext.SignOutAsync(identity.Value.BearerScheme);
        if (response is not null) {
            return Content(response.Body, response.ContentType);
        }

        throw new NoContentException();
    }

    private static async Task ClearSecondFactorSchemesAsync(HttpContext http, IAuthenticationSchemeProvider schemes) {
        if (await schemes.GetSchemeAsync(IdentityConstants.ExternalScheme) is not null) {
            await http.SignOutAsync(IdentityConstants.ExternalScheme);
        }

        if (await schemes.GetSchemeAsync(IdentityConstants.TwoFactorUserIdScheme) is not null) {
            await http.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
        }
    }

    private async Task<IActionResult> BearerSignInAsync(
        ClaimsPrincipal principal,
        bool            useCookies = false,
        bool            renewal    = false,
        bool            updateUser = false
    ) {
        // Host authentication completes here for fresh sign-ins: observers may bind session
        // identity to the ticket before either transport serializes it. A renewal replays an
        // already-issued ticket whose session lineage is preserved by the refresh rebuild, so
        // observers stay off it — no fresh minting or mirror rebinding on browserless renewal.
        if (!renewal) {
            foreach (var observer in observers) {
                await observer.OnSigningInAsync(principal, HttpContext.User, HttpContext.RequestAborted);
            }
        }

        if (useCookies) {
            await HttpContext.SignInAsync(identity.Value.ApplicationScheme, principal);
        }

        if (updateUser) {
            HttpContext.User = principal;
        }

        return SignIn(principal, identity.Value.BearerScheme);
    }
}
