using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Advice;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Managers;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Entity.Repository;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Services;

/// <summary>Applies client metadata and credential invariants for registration and provisioning.</summary>
public interface IRegistrationMetadataPolicy<TApp> where TApp : SchemataApplication
{
    Task<TApp> PrepareCreateAsync(RegisterRequest request, AdviceContext context, CancellationToken ct);

    /// <summary>Applies replacement metadata and returns whether the previous configuration used a client secret.</summary>
    Task<bool> PrepareReplaceAsync(TApp application, RegisterRequest request, AdviceContext context, CancellationToken ct);

    /// <summary>Runs request advisors and checks whether the issuer can serve the resulting response algorithms.</summary>
    Task ValidateAsync(TApp application, RegisterRequest request, AdviceContext context, CancellationToken ct);

    /// <summary>Stages key metadata and revokes obsolete client secrets in the caller's transaction.</summary>
    Task StageSecurityAsync(TApp application, RegisterRequest request, bool hadSecret, IUnitOfWork transaction, CancellationToken ct);
}

internal sealed class RegistrationMetadataPolicy<TApp, TSecurity>(
    IOptions<SchemataAuthorizationOptions> options,
    IHttpClientFactory http,
    ISecurityStore<TSecurity> securities,
    IApplicationSecurityMetadataStore metadata
) : IRegistrationMetadataPolicy<TApp>
    where TApp : SchemataApplication, new()
    where TSecurity : SchemataSecurity, new()
{
    public Task<TApp> PrepareCreateAsync(RegisterRequest request, AdviceContext context, CancellationToken ct) {
        PairwiseSubjectPolicy.ValidateRegistration(request.SubjectType, context.ServiceProvider, options.Value);
        return RegistrationMetadataMapper.ToApplicationAsync<TApp>(request, options, http, ct);
    }

    public async Task<bool> PrepareReplaceAsync(TApp application, RegisterRequest request, AdviceContext context, CancellationToken ct) {
        PairwiseSubjectPolicy.ValidateRegistration(request.SubjectType, context.ServiceProvider, options.Value);
        var hadSecret = SchemataApplicationMetadata.RequiresClientSecret(application);
        var priorMethod = SchemataApplicationMetadata.EffectiveAuthMethod(application);
        var nextMethod = RegistrationMetadataMapper.EffectiveAuthMethod(request);
        if (hadSecret && nextMethod == ClientAuthMethods.ClientSecretJwt && priorMethod != nextMethod
            || priorMethod == ClientAuthMethods.ClientSecretJwt
            && nextMethod is ClientAuthMethods.ClientSecretBasic or ClientAuthMethods.ClientSecretPost) {
            throw new OAuthException(OAuthErrors.InvalidClientMetadata, AuthorizationResources.INVALID_CLIENT_METADATA);
        }

        await RegistrationMetadataMapper.ApplyAsync(application, request, options, http, ct);
        return hadSecret;
    }

    public async Task ValidateAsync(TApp application, RegisterRequest request, AdviceContext context, CancellationToken ct) {
        if (await Advisor.For<IRegistrationRequestAdvisor<TApp>>()
                         .RunAsync(context, request, application, ct) != AdviseResult.Continue) {
            throw new OAuthException(OAuthErrors.InvalidClientMetadata, AuthorizationResources.INVALID_CLIENT_CREDENTIALS);
        }

        var idAlgorithm = SchemataApplicationMetadata.HasScope(application, Scopes.OpenId)
            ? TokenService<TSecurity>.ResolveIdTokenSigningAlgorithm(application.IdTokenSignedResponseAlg) : null;
        var userInfoAlgorithm = application.UserinfoSignedResponseAlg;
        var needsId = !string.IsNullOrWhiteSpace(idAlgorithm);
        var needsUserInfo = !string.IsNullOrWhiteSpace(userInfoAlgorithm);
        if (!needsId && !needsUserInfo) {
            return;
        }
        if (idAlgorithm == "none" || userInfoAlgorithm == "none") {
            throw new OAuthException(OAuthErrors.InvalidClientMetadata, AuthorizationResources.INVALID_CLIENT_METADATA);
        }

        var issuer = options.Value.Issuer ?? throw new InvalidOperationException("Authorization issuer is not configured.");
        await foreach (var row in securities.ListByParentAsync(SecurityParents.Issuer(issuer), null,
                           SecurityConstants.Usages.Signing, SecurityConstants.Statuses.Valid, ct)) {
            var algorithm = SecurityKeyAdapter.ToSigningAlgorithm(row.Algorithm);
            if (algorithm == idAlgorithm) needsId = false;
            if (algorithm == userInfoAlgorithm) needsUserInfo = false;
            if (!needsId && !needsUserInfo) {
                return;
            }
        }

        throw new OAuthException(OAuthErrors.InvalidClientMetadata, AuthorizationResources.INVALID_CLIENT_METADATA);
    }

    public async Task StageSecurityAsync(
        TApp application, RegisterRequest request, bool hadSecret, IUnitOfWork transaction, CancellationToken ct
    ) {
        await metadata.ReplaceAsync(application, request, transaction, ct);
        if (hadSecret && !SchemataApplicationMetadata.RequiresClientSecret(application)) {
            await metadata.RevokeClientSecretsAsync(application, transaction, ct);
        }
    }
}
