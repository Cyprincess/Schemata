using System;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions;
using Schemata.Identity.Foundation;
using Schemata.Identity.Foundation.Commands;
using Schemata.Identity.Foundation.Handlers;
using Schemata.Identity.Foundation.Queries;
using Schemata.Identity.Skeleton;
using Schemata.Identity.Skeleton.Claims;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Models;
using Schemata.Identity.Skeleton.Services;
using Schemata.Core;
using Schemata.Identity.Foundation.Services;
using Schemata.Messaging.Skeleton;

namespace Microsoft.AspNetCore.Builder;

public static class IdentityCapabilityExtensions
{
    /// <summary>Selects the username, email, and phone alias policy for registration and login.</summary>
    public static SchemataIdentityBuilder<TUser, TRole> UseUserNameAliases<TUser, TRole>(
        this SchemataIdentityBuilder<TUser, TRole> builder,
        UserNameAliasMode mode
    ) where TUser : SchemataUser, new() where TRole : SchemataRole {
        var implementation = mode switch {
            UserNameAliasMode.Disabled => typeof(DisabledUserAliasResolver),
            UserNameAliasMode.Enabled  => typeof(EnabledUserAliasResolver),
            UserNameAliasMode.Explicit => typeof(ExplicitUserAliasResolver),
            var _                      => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
        };
        builder.Services.Replace(ServiceDescriptor.Scoped(typeof(IUserAliasResolver), implementation));
        return builder;
    }

    private const string RegistryKey = "Schemata.Identity.CapabilityRegistry";

    internal static IdentityCapabilityRegistry GetOrAddIdentityCapabilities(
        this IServiceCollection services,
        SchemataOptions         schemata
    ) {
        var registry = schemata.Get<IdentityCapabilityRegistry>(RegistryKey);
        if (registry is null) {
            registry = new();
            schemata.Set(RegistryKey, registry);
        }

        services.TryAddSingleton(registry);
        return registry;
    }

    private static void EnableCapability<TUser, TRole>(
        this SchemataIdentityBuilder<TUser, TRole> builder,
        params string[]                            capabilities
    ) where TUser : SchemataUser, new() where TRole : SchemataRole {
        var registry = builder.Services.GetOrAddIdentityCapabilities(builder.Schemata);
        foreach (var capability in capabilities) {
            registry.Enable(capability);
        }
    }

    public static SchemataIdentityBuilder<TUser, TRole> UseRegistration<TUser, TRole>(this SchemataIdentityBuilder<TUser, TRole> builder)
        where TUser : SchemataUser, new() where TRole : SchemataRole {
        builder.EnableCapability(IdentityCapabilities.Register);
        builder.Services.TryAddScoped<IRequestHandler<RegisterUserRequest<TUser>, IdentityResult<ClaimsPrincipal>>, RegisterUserHandler<TUser>>();
        return builder;
    }
    public static SchemataIdentityBuilder<TUser, TRole> UseAccountConfirmation<TUser, TRole>(this SchemataIdentityBuilder<TUser, TRole> builder)
        where TUser : SchemataUser, new() where TRole : SchemataRole {
        builder.EnableCapability(IdentityCapabilities.Confirm, IdentityCapabilities.Code);
        builder.Services.TryAddScoped<IRequestHandler<ConfirmUserRequest<TUser>, IdentityResult<Unit>>, ConfirmUserHandler<TUser>>();
        builder.Services.TryAddScoped<IRequestHandler<SendUserConfirmationCodeRequest<TUser>, IdentityResult<Unit>>, SendUserConfirmationCodeHandler<TUser>>();
        return builder;
    }
    public static SchemataIdentityBuilder<TUser, TRole> UsePasswordReset<TUser, TRole>(this SchemataIdentityBuilder<TUser, TRole> builder)
        where TUser : SchemataUser, new() where TRole : SchemataRole {
        builder.EnableCapability(IdentityCapabilities.Forgot, IdentityCapabilities.Reset);
        builder.Services.TryAddScoped<IRequestHandler<ForgotUserPasswordRequest<TUser>, IdentityResult<Unit>>, ForgotUserPasswordHandler<TUser>>();
        builder.Services.TryAddScoped<IRequestHandler<ResetUserPasswordRequest<TUser>, IdentityResult<Unit>>, ResetUserPasswordHandler<TUser>>();
        return builder;
    }
    public static SchemataIdentityBuilder<TUser, TRole> UsePasswordChange<TUser, TRole>(this SchemataIdentityBuilder<TUser, TRole> builder)
        where TUser : SchemataUser, new() where TRole : SchemataRole {
        builder.EnableCapability(IdentityCapabilities.Password);
        builder.Services.TryAddScoped<IRequestHandler<ChangeUserPasswordRequest<TUser>, IdentityResult<Unit>>, ChangeUserPasswordHandler<TUser>>();
        return builder;
    }
    public static SchemataIdentityBuilder<TUser, TRole> UseEmailChange<TUser, TRole>(this SchemataIdentityBuilder<TUser, TRole> builder)
        where TUser : SchemataUser, new() where TRole : SchemataRole {
        builder.EnableCapability(IdentityCapabilities.Email, IdentityCapabilities.Confirm);
        builder.Services.TryAddScoped<IRequestHandler<ChangeUserEmailRequest<TUser>, IdentityResult<Unit>>, ChangeUserEmailHandler<TUser>>();
        builder.Services.TryAddScoped<IRequestHandler<ConfirmUserRequest<TUser>, IdentityResult<Unit>>, ConfirmUserHandler<TUser>>();
        return builder;
    }
    public static SchemataIdentityBuilder<TUser, TRole> UsePhoneNumberChange<TUser, TRole>(this SchemataIdentityBuilder<TUser, TRole> builder)
        where TUser : SchemataUser, new() where TRole : SchemataRole {
        builder.EnableCapability(IdentityCapabilities.Phone, IdentityCapabilities.Confirm);
        builder.Services.TryAddScoped<IRequestHandler<ChangeUserPhoneRequest<TUser>, IdentityResult<Unit>>, ChangeUserPhoneHandler<TUser>>();
        builder.Services.TryAddScoped<IRequestHandler<ConfirmUserRequest<TUser>, IdentityResult<Unit>>, ConfirmUserHandler<TUser>>();
        return builder;
    }
    public static SchemataIdentityBuilder<TUser, TRole> UseTwoFactorAuthentication<TUser, TRole>(this SchemataIdentityBuilder<TUser, TRole> builder)
        where TUser : SchemataUser, new() where TRole : SchemataRole {
        builder.EnableCapability(IdentityCapabilities.Authenticator, IdentityCapabilities.Enroll, IdentityCapabilities.Downgrade);
        builder.Services.TryAddScoped<IRequestHandler<GetUserAuthenticatorRequest<TUser>, IdentityResult<AuthenticatorResponse>>, GetUserAuthenticatorHandler<TUser>>();
        builder.Services.TryAddScoped<IRequestHandler<EnrollUserAuthenticatorRequest<TUser>, IdentityResult<Unit>>, EnrollUserAuthenticatorHandler<TUser>>();
        builder.Services.TryAddScoped<IRequestHandler<DowngradeUserAuthenticatorRequest<TUser>, IdentityResult<Unit>>, DowngradeUserAuthenticatorHandler<TUser>>();
        return builder;
    }
}
