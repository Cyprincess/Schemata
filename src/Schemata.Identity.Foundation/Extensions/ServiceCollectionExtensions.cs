using System;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions;
using Schemata.Entity.Repository;
using Schemata.Identity.Foundation;
using Schemata.Identity.Foundation.Advisors;
using Schemata.Identity.Foundation.Commands;
using Schemata.Identity.Foundation.Controllers;
using Schemata.Identity.Foundation.Handlers;
using Schemata.Identity.Foundation.Queries;
using Schemata.Identity.Foundation.Runtime;
using Schemata.Identity.Foundation.Services;
using Schemata.Identity.Skeleton;
using Schemata.Identity.Skeleton.Advisors;
using Schemata.Identity.Skeleton.Claims;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Json;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Identity.Skeleton.Mutations;
using Schemata.Identity.Skeleton.Models;
using Schemata.Identity.Skeleton.Services;
using Schemata.Dispatch;
using static Schemata.Abstractions.SchemataConstants;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
///     Extension methods registering Schemata's Identity-backed API surface.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    ///     Registers Identity operation and request handlers for one user type. The host owns the
    ///     dispatcher, advisor chain, stores and mutation services.
    /// </summary>
    /// <typeparam name="TUser">User entity type.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddIdentityExecution<TUser>(this IServiceCollection services)
        where TUser : SchemataUser, new() {
        IdentityLocalization.EnsureRegistered();
        services.TryAddScoped<IdentityOperationHandler<TUser>>();
        AddIdentityHandlers<TUser>(services);
        services.TryAddScoped<IdentityHandler<TUser>>();

        return services;
    }

    /// <summary>
    ///     Registers the Identity API endpoints, the Schemata user manager and claims-principal
    ///     factory, the request-advisor chain, the closed stores and mutation owners, the default
    ///     no-op mail and message senders, and the claim-store JSON converter.
    /// </summary>
    /// <typeparam name="TUser">User entity type.</typeparam>
    /// <typeparam name="TRole">Role entity type.</typeparam>
    /// <typeparam name="TUserClaim">User claim entity type.</typeparam>
    /// <typeparam name="TRoleClaim">Role claim entity type.</typeparam>
    /// <typeparam name="TUserLogin">User login entity type.</typeparam>
    /// <typeparam name="TUserToken">User token entity type.</typeparam>
    /// <typeparam name="TUserRole">User-role link entity type.</typeparam>
    /// <typeparam name="TUserStore">User store implementation type.</typeparam>
    /// <typeparam name="TRoleStore">Role store implementation type.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Identity options configuration.</param>
    /// <param name="build">Applied to the <see cref="IdentityBuilder" /> once it is assembled.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSchemataIdentity<TUser, TRole, TUserClaim, TRoleClaim, TUserLogin, TUserToken,
        TUserRole, TUserStore, TRoleStore>(
        this IServiceCollection services,
        Action<IdentityOptions> configure,
        Action<IdentityBuilder> build
    )
        where TUser : SchemataUser, new()
        where TRole : SchemataRole, new()
        where TUserClaim : SchemataUserClaim, new()
        where TRoleClaim : SchemataRoleClaim, new()
        where TUserLogin : SchemataUserLogin, new()
        where TUserToken : SchemataUserToken, new()
        where TUserRole : SchemataUserRole, new()
        where TUserStore : class, IUserStore<TUser>
        where TRoleStore : class, IRoleStore<TRole> {
        IdentityLocalization.EnsureRegistered();
        services.Configure<JsonSerializerOptions>(options => {
            options.Converters.Add(ClaimStoreJsonConverter.Instance);
        });

        services.Configure<JsonOptions>(options => {
            options.SerializerOptions.Converters.Add(ClaimStoreJsonConverter.Instance);
        });

        services.Configure<Microsoft.AspNetCore.Mvc.JsonOptions>(options => {
            options.JsonSerializerOptions.Converters.Add(ClaimStoreJsonConverter.Instance);
        });

        services.AddMvcCore()
                .ConfigureApplicationPartManager(manager => {
                     manager.FeatureProviders.Add(new IdentityControllerFeatureProvider(typeof(AuthenticateController<TUser>)));
                 });
        services.AddOptions<Microsoft.AspNetCore.Mvc.MvcOptions>()
            .Configure<IServiceProviderIsService>((mvc, installed) => mvc.Conventions.Add(new IdentityControllerConvention<TUser>(installed)));

        services.AddDispatch();
        AddIdentityExecution<TUser>(services);
        AddIdentityContracts<TUser>(services);

        services.TryAddEnumerable(ServiceDescriptor.Scoped<IIdentityRequestAdvisor<ConfirmRequest, IdentityResult<Unit>>, AdviceRequestConfirmValidation>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IIdentityRequestAdvisor<ProfileRequest, IdentityResult<Unit>>, AdviceRequestEmailValidation<TUser>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IIdentityRequestAdvisor<ProfileRequest, IdentityResult<Unit>>, AdviceRequestPhoneValidation<TUser>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IIdentityRequestAdvisor<ProfileRequest, IdentityResult<Unit>>, AdviceRequestPasswordValidation<TUser>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IIdentityRequestAdvisor<AuthenticatorRequest, IdentityResult<Unit>>, AdviceRequestEnrollValidation<TUser>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IIdentityRequestAdvisor<AuthenticatorRequest, IdentityResult<Unit>>, AdviceRequestDowngradeValidation>());

        services.TryAddScoped<IUserStore<TUser>, TUserStore>();
        services.TryAddScoped<IRoleStore<TRole>, TRoleStore>();
        services.TryAddScoped<IResourceMutation<TUser>, UserResourceMutation<TUser, TUserClaim, TUserRole, TUserLogin, TUserToken>>();
        services.TryAddScoped<IResourceMutation<TRole>, RoleResourceMutation<TRole, TRoleClaim, TUserRole>>();

        services.Configure<IdentityOptions>(o => {
            o.ClaimsIdentity.UserIdClaimType        = IdentityClaims.Subject;
            o.ClaimsIdentity.UserNameClaimType      = IdentityClaims.PreferredUsername;
            o.ClaimsIdentity.EmailClaimType         = IdentityClaims.Email;
            o.ClaimsIdentity.RoleClaimType          = IdentityClaims.Role;
            o.ClaimsIdentity.SecurityStampClaimType = IdentityClaims.SecurityStamp;
        });

        services.TryAddScoped<ILookupNormalizer, UsernameCaseMappedNormalizer>();
        services.TryAddScoped<IEmailNormalizer, DefaultEmailNormalizer>();
        services.TryAddScoped<IPhoneNumberNormalizer, E164PhoneNumberNormalizer>();
        services.TryAddScoped<IUserAliasResolver, DisabledUserAliasResolver>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IIdentityAliasUniquenessAdvisor<>), typeof(AdviceAliasUniqueness<>)));
        services.TryAddScoped<IUserValidator<TUser>, PrecisUserValidator<TUser>>();
        var builder = services.AddIdentityApiEndpoints<TUser>(configure)
                              .AddRoles<TRole>()
                              .AddUserManager<SchemataUserManager<TUser>>()
                              .AddRoleManager<SchemataRoleManager<TRole>>()
                              .AddErrorDescriber<SchemataErrorDescriber>()
                              .AddSignInManager<SchemataSignInManager<TUser>>()
                              .AddClaimsPrincipalFactory<SchemataUserClaimsPrincipalFactory<TUser, TRole>>();

        // Registered after AddIdentityApiEndpoints so this assignment is the last one applied to the
        // application cookie's redirect event.
        services.Configure<CookieAuthenticationOptions>(
            IdentityConstants.ApplicationScheme,
            o => o.Events.OnRedirectToLogin = LoginContinuation.RedirectToLoginAsync);

        build(builder);

        return services;
    }

    private static void AddIdentityHandlers<TUser>(IServiceCollection services)
        where TUser : SchemataUser, new() {
        var user            = typeof(TUser);
        var principalResult = typeof(IdentityResult<ClaimsPrincipal>);
        AddHandler(services, typeof(LoginUserRequest<>), typeof(SignInDecision), typeof(LoginUserHandler<>), user);
        AddHandler(services, typeof(RefreshUserRequest<>), principalResult, typeof(RefreshUserHandler<>), user);
        AddHandler(
            services,
            typeof(GetUserProfileQuery<>),
            typeof(IdentityResult<ClaimsStore>),
            typeof(GetUserProfileHandler<>),
            user);
    }

    private static void AddIdentityContracts<TUser>(IServiceCollection services)
        where TUser : SchemataUser, new() {
        services.AddRequestContract<LoginUserRequest<TUser>, SignInDecision>(SchemataIdentityConstants.Contracts.Login);
        services.AddRequestContract<RefreshUserRequest<TUser>, IdentityResult<ClaimsPrincipal>>(SchemataIdentityConstants.Contracts.Refresh);
        services.AddRequestContract<GetUserProfileQuery<TUser>, IdentityResult<ClaimsStore>>(SchemataIdentityConstants.Contracts.GetProfile);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRequestContractContributor, IdentityContractContributor<TUser>>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRequestFailureCodec, IdentityFailureCodec>());

        services.TryAddScoped<IRequestCodec<LoginUserRequest<TUser>, SignInDecision>, LoginUserRequestCodec<TUser>>();
        services.TryAddScoped<IRequestCodec<RefreshUserRequest<TUser>, IdentityResult<ClaimsPrincipal>>, RefreshUserRequestCodec<TUser>>();
        services.TryAddScoped<IRequestCodec<RegisterUserRequest<TUser>, SignInDecision>, RegisterUserRequestCodec<TUser>>();
        services.TryAddScoped<IRequestCodec<GetUserProfileQuery<TUser>, IdentityResult<ClaimsStore>>, GetUserProfileCodec<TUser>>();
        services.TryAddScoped<IRequestCodec<GetUserAuthenticatorRequest<TUser>, IdentityResult<AuthenticatorResponse>>, GetUserAuthenticatorCodec<TUser>>();

        services.TryAddScoped<IRequestCodec<ConfirmUserRequest<TUser>, IdentityResult<Unit>>>(_ =>
            new IdentityUnitRequestCodec<ConfirmUserRequest<TUser>, ConfirmRequest>(r => r.Request, (p, u) => new(p, u)));
        services.TryAddScoped<IRequestCodec<SendUserConfirmationCodeRequest<TUser>, IdentityResult<Unit>>>(_ =>
            new IdentityUnitRequestCodec<SendUserConfirmationCodeRequest<TUser>, ForgetRequest>(r => r.Request, (p, u) => new(p, u)));
        services.TryAddScoped<IRequestCodec<ForgotUserPasswordRequest<TUser>, IdentityResult<Unit>>>(_ =>
            new IdentityUnitRequestCodec<ForgotUserPasswordRequest<TUser>, ForgetRequest>(r => r.Request, (p, u) => new(p, u)));
        services.TryAddScoped<IRequestCodec<ResetUserPasswordRequest<TUser>, IdentityResult<Unit>>>(_ =>
            new IdentityUnitRequestCodec<ResetUserPasswordRequest<TUser>, ResetRequest>(r => r.Request, (p, u) => new(p, u)));
        services.TryAddScoped<IRequestCodec<ChangeUserEmailRequest<TUser>, IdentityResult<Unit>>>(_ =>
            new IdentityUnitRequestCodec<ChangeUserEmailRequest<TUser>, ProfileRequest>(r => r.Request, (p, u) => new(p, u)));
        services.TryAddScoped<IRequestCodec<ChangeUserPhoneRequest<TUser>, IdentityResult<Unit>>>(_ =>
            new IdentityUnitRequestCodec<ChangeUserPhoneRequest<TUser>, ProfileRequest>(r => r.Request, (p, u) => new(p, u)));
        services.TryAddScoped<IRequestCodec<ChangeUserPasswordRequest<TUser>, IdentityResult<Unit>>>(_ =>
            new IdentityUnitRequestCodec<ChangeUserPasswordRequest<TUser>, ProfileRequest>(r => r.Request, (p, u) => new(p, u)));
        services.TryAddScoped<IRequestCodec<EnrollUserAuthenticatorRequest<TUser>, IdentityResult<Unit>>>(_ =>
            new IdentityUnitRequestCodec<EnrollUserAuthenticatorRequest<TUser>, AuthenticatorRequest>(r => r.Request, (p, u) => new(p, u)));
        services.TryAddScoped<IRequestCodec<DowngradeUserAuthenticatorRequest<TUser>, IdentityResult<Unit>>>(_ =>
            new IdentityUnitRequestCodec<DowngradeUserAuthenticatorRequest<TUser>, AuthenticatorRequest>(r => r.Request, (p, u) => new(p, u)));
    }

    private static void AddHandler(
        IServiceCollection services,
        Type               request,
        Type               response,
        Type               handler,
        Type               user
    ) {
        services.TryAddScoped(
            typeof(IRequestHandler<,>).MakeGenericType(request.MakeGenericType(user), response),
            handler.MakeGenericType(user));
    }

}
