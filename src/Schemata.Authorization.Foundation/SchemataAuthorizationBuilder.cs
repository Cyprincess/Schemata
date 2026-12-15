using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Features;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Core;
using Schemata.Core.Features;

namespace Schemata.Authorization.Foundation;

/// <summary>
///     Configures Schemata Authorization services and flow features for the selected application,
///     authorization, scope, and subject-mapping entity types. The security and token entity types
///     are resolved when features configure services.
/// </summary>
/// <typeparam name="TApp">The application entity type.</typeparam>
/// <typeparam name="TAuth">The authorization entity type.</typeparam>
/// <typeparam name="TScope">The scope entity type.</typeparam>
/// <typeparam name="TSubjectMapping">The pairwise subject-mapping entity type.</typeparam>
public sealed class SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> : IAuthorizationBuilder
    where TApp : SchemataApplication, new()
    where TAuth : SchemataAuthorization, new()
    where TScope : SchemataScope
    where TSubjectMapping : SchemataSubjectMapping, new()
{
    /// <summary>
    ///     Creates an authorization builder over the host options, configurator store, and service collection.
    /// </summary>
    /// <param name="schemata">The host Schemata options.</param>
    /// <param name="configurators">The configurator store used by feature registration.</param>
    /// <param name="services">The service collection being configured.</param>
    internal SchemataAuthorizationBuilder(
        SchemataOptions    schemata,
        Configurators      configurators,
        IServiceCollection services
    ) {
        Schemata      = schemata;
        Configurators = configurators;
        Services      = services;
    }

    public void AddFeature<T>()
        where T : ISimpleFeature {
        Schemata.AddFeature<T>();
    }

    /// <summary>
    ///     Gets the host Schemata options used by authorization feature registration.
    /// </summary>
    public SchemataOptions Schemata { get; }

    /// <summary>
    ///     Gets the configurator store that collects authorization flow features.
    /// </summary>
    internal Configurators Configurators { get; }

    /// <summary>
    ///     Gets the service collection being configured.
    /// </summary>
    public IServiceCollection Services { get; }

    /// <summary>
    ///     Adds an authorization flow feature to the registration pipeline.
    /// </summary>
    /// <typeparam name="T">The flow feature type to instantiate and register.</typeparam>
    /// <returns>The current builder.</returns>
    public SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddFlowFeature<T>()
        where T : IAuthorizationFlowFeature, new() {
        Configurators.Set<List<IAuthorizationFlowFeature>>(features => { features.Add(new T()); });

        return this;
    }

    /// <summary>Validates signed JWT access tokens without consulting their token rows.</summary>
    /// <remarks>Configure <see cref="SchemataAuthorizationOptions.AccessTokenFormat" /> for signed JWT issuance.
    /// Token-row revocation is not observed; use short access-token lifetimes. DPoP proof validation retains its nonce and replay checks.</remarks>
    public SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> UseStatelessJwtValidation() {
        AddDeferredFlow((security, token) => CreateFlow(
            typeof(StatelessJwtValidationFeature<,,>), typeof(TApp), security, token));
        return this;
    }

    private void AddDeferredFlow(Func<Type, Type, IAuthorizationFlowFeature> factory) {
        Configurators.Set<List<Func<Type, Type, IAuthorizationFlowFeature>>>(factories => { factories.Add(factory); });
    }

    private static IAuthorizationFlowFeature CreateFlow(Type openGeneric, params Type[] typeArguments) {
        if (Activator.CreateInstance(openGeneric.MakeGenericType(typeArguments)) is not IAuthorizationFlowFeature feature) {
            throw new InvalidOperationException($"Unable to instantiate {openGeneric.FullName}.");
        }

        return feature;
    }

    internal SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddAuthorizationCodeFlow(
        Action<CodeFlowOptions>? configure
    ) {
        if (configure is not null) {
            Configurators.Set(configure);
        }

        AddFlowFeature<TokenFeature>();
        AddFlowFeature<InteractionFeature>();
        AddDeferredFlow((security, token) => CreateFlow(
            typeof(AuthorizationCodeFlowFeature<,,,,>),
            typeof(TApp), typeof(TAuth), typeof(TScope), security, token));

        return this;
    }

    internal SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddRefreshTokenFlow(
        Action<RefreshTokenFlowOptions>? configure
    ) {
        if (configure is not null) {
            Configurators.Set(configure);
        }

        AddFlowFeature<TokenFeature>();
        AddDeferredFlow((security, token) => CreateFlow(
            typeof(RefreshTokenFlowFeature<,,>),
            typeof(TApp), security, token));

        return this;
    }

    internal SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddDeviceFlow() {
        AddFlowFeature<TokenFeature>();
        AddFlowFeature<InteractionFeature>();
        AddDeferredFlow((_, token) => CreateFlow(
            typeof(DeviceFlowFeature<,,,>),
            typeof(TApp), typeof(TAuth), typeof(TScope), token));

        return this;
    }

    internal SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddJwtBearerGrant() {
        AddFlowFeature<TokenFeature>();
        AddDeferredFlow((_, token) => CreateFlow(
            typeof(JwtBearerGrantFeature<,>),
            typeof(TApp), token));

        return this;
    }

    internal SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddResourceOwnerPasswordFlow() {
        AddFlowFeature<TokenFeature>();
        AddFlowFeature<ResourceOwnerPasswordFlowFeature<TApp>>();

        return this;
    }

    internal SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddPushedAuthorizationRequests(
        Action<PushedAuthorizationRequestsOptions>? configure
    ) {
        if (configure is not null) {
            Configurators.Set(configure);
        }

        AddFlowFeature<TokenFeature>();
        AddDeferredFlow((_, token) => CreateFlow(
            typeof(PushedAuthorizationRequestsFeature<,>),
            typeof(TApp), token));

        return this;
    }

    internal SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddNativeSingleSignOn(
        Action<NativeSingleSignOnOptions>? configure
    ) {
        if (configure is not null) {
            Configurators.Set(configure);
        }

        AddFlowFeature<TokenFeature>();
        AddFlowFeature<TokenExchangeFeature<TApp>>();
        AddDeferredFlow((security, token) => CreateFlow(
            typeof(NativeSingleSignOnFeature<,,,>),
            typeof(TApp), typeof(TAuth), security, token));

        return this;
    }

    internal SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddClientAssertionAuthentication() {
        AddDeferredFlow((security, token) => CreateFlow(
            typeof(ClientAssertionAuthenticationFeature<,,>),
            typeof(TApp), security, token));

        return this;
    }

    internal SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddJwtSecuredAuthorizationRequests(
        Action<JwtSecuredAuthorizationRequestsOptions>? configure
    ) {
        if (configure is not null) {
            Configurators.Set(configure);
        }

        AddDeferredFlow((security, _) => CreateFlow(
            typeof(JwtSecuredAuthorizationRequestsFeature<,>),
            typeof(TApp), security));

        return this;
    }

    internal SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddExternalRequestObjects(
        Action<ExternalRequestObjectOptions>? configure
    ) {
        if (configure is not null) {
            Configurators.Set(configure);
        }

        AddFlowFeature<ExternalRequestObjectsFeature<TApp>>();

        return this;
    }

    internal SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddUserInfo() {
        AddDeferredFlow((security, _) => CreateFlow(
            typeof(UserInfoFeature<,>),
            typeof(TApp), security));

        return this;
    }

    internal SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddIntrospection() {
        AddDeferredFlow((security, token) => CreateFlow(
            typeof(IntrospectionFeature<,,>),
            typeof(TApp), security, token));

        return this;
    }

    internal SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddDynamicClientRegistration() {
        AddDeferredFlow((security, token) => CreateFlow(
            typeof(DynamicRegistrationFeature<,,>),
            typeof(TApp), security, token));

        return this;
    }

    internal SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddRegistrationReplace() {
        AddDeferredFlow((security, token) => CreateFlow(
            typeof(RegistrationReplaceFeature<,,>),
            typeof(TApp), security, token));

        return this;
    }

    internal SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddRegistrationDelete() {
        AddDeferredFlow((security, token) => CreateFlow(
            typeof(RegistrationDeleteFeature<,,>),
            typeof(TApp), security, token));

        return this;
    }

    internal SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddRevocation() {
        AddDeferredFlow((_, token) => CreateFlow(
            typeof(RevocationFeature<,>),
            typeof(TApp), token));

        return this;
    }

    internal SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddFrontChannelLogout() {
        AddDeferredFlow((_, token) => CreateFlow(
            typeof(FrontChannelLogoutFeature<,>),
            typeof(TApp), token));

        return this;
    }

    internal SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddBackChannelLogout() {
        AddDeferredFlow((security, token) => CreateFlow(
            typeof(BackChannelLogoutFeature<,,,>),
            typeof(TApp), typeof(TSubjectMapping), security, token));

        return this;
    }

    internal SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddEndSession() {
        AddDeferredFlow((security, token) => CreateFlow(
            typeof(EndSessionFeature<,,>),
            typeof(TApp), security, token));
        AddFlowFeature<InteractionFeature>();

        return this;
    }

    internal SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> AddDemonstratingProofOfPossession(
        Action<DPopOptions>? configure
    ) {
        if (configure is not null) {
            Configurators.Set(configure);
        }

        AddDeferredFlow((security, token) => CreateFlow(
            typeof(DemonstratingProofOfPossessionFeature<,,>),
            typeof(TApp), security, token));

        return this;
    }
}
