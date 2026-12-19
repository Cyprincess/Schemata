#nullable enable

using System;
using System.Security.Claims;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Identity.Foundation.Commands;
using Schemata.Identity.Foundation.Controllers;
using Schemata.Identity.Foundation.Queries;
using Schemata.Identity.Skeleton;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Models;
using Schemata.Messaging.Skeleton;

namespace Schemata.Identity.Foundation.Runtime;

internal sealed class IdentityControllerConvention<TUser>(IServiceProviderIsService installed) : IControllerModelConvention
    where TUser : SchemataUser, new()
{
    public void Apply(ControllerModel controller) {
        if (controller.ControllerType != typeof(AuthenticateController<TUser>)) {
            return;
        }

        for (var i = controller.Actions.Count - 1; i >= 0; i--) {
            Type? handler = controller.Actions[i].ActionName switch {
                nameof(AuthenticateController<TUser>.Register) => typeof(IRequestHandler<RegisterUserRequest<TUser>, IdentityResult<ClaimsPrincipal>>),
                nameof(AuthenticateController<TUser>.Confirm) => typeof(IRequestHandler<ConfirmUserRequest<TUser>, IdentityResult<Unit>>),
                nameof(AuthenticateController<TUser>.Code) => typeof(IRequestHandler<SendUserConfirmationCodeRequest<TUser>, IdentityResult<Unit>>),
                nameof(AuthenticateController<TUser>.Forgot) => typeof(IRequestHandler<ForgotUserPasswordRequest<TUser>, IdentityResult<Unit>>),
                nameof(AuthenticateController<TUser>.Reset) => typeof(IRequestHandler<ResetUserPasswordRequest<TUser>, IdentityResult<Unit>>),
                nameof(AuthenticateController<TUser>.Email) => typeof(IRequestHandler<ChangeUserEmailRequest<TUser>, IdentityResult<Unit>>),
                nameof(AuthenticateController<TUser>.Phone) => typeof(IRequestHandler<ChangeUserPhoneRequest<TUser>, IdentityResult<Unit>>),
                nameof(AuthenticateController<TUser>.Password) => typeof(IRequestHandler<ChangeUserPasswordRequest<TUser>, IdentityResult<Unit>>),
                nameof(AuthenticateController<TUser>.Authenticator) => typeof(IRequestHandler<GetUserAuthenticatorRequest<TUser>, IdentityResult<AuthenticatorResponse>>),
                nameof(AuthenticateController<TUser>.Enroll) => typeof(IRequestHandler<EnrollUserAuthenticatorRequest<TUser>, IdentityResult<Unit>>),
                nameof(AuthenticateController<TUser>.Downgrade) => typeof(IRequestHandler<DowngradeUserAuthenticatorRequest<TUser>, IdentityResult<Unit>>),
                _ => null,
            };
            if (handler is not null && !installed.IsService(handler)) {
                controller.Actions.RemoveAt(i);
            }
        }
    }
}
