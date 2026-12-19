#nullable enable

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Security.Skeleton.Entities;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Advisors;

internal sealed class AdviceRegistrationJwtSecuredAuthorizationRequests<TApp, TSecurity>(
    IOptions<JwtSecuredAuthorizationRequestsOptions> options,
    RequestObjectDecrypter<TSecurity> decrypter
) : IRegistrationRequestAdvisor<TApp>
    where TApp : SchemataApplication
    where TSecurity : SchemataSecurity, new()
{
    public int Order => SchemataConstants.Orders.Extension;

    public async Task<AdviseResult> AdviseAsync(
        AdviceContext     ctx,
        RegisterRequest   request,
        TApp              application,
        CancellationToken ct = default
    ) {
        if (!string.IsNullOrWhiteSpace(request.RequestObjectSigningAlg)
            && (!options.Value.SigningAlgorithms.Contains(request.RequestObjectSigningAlg)
                || request.RequestObjectSigningAlg == SecurityAlgorithms.None
                    && (options.Value.RequireForAllClients || request.RequireSignedRequestObject == true))) {
            throw new OAuthException(
                OAuthErrors.InvalidClientMetadata,
                AuthorizationResources.REQUEST_OBJECT_SIGNING_ALG_NOT_SUPPORTED,
                new Dictionary<string, string?> { ["value"] = request.RequestObjectSigningAlg });
        }

        if (!string.IsNullOrWhiteSpace(request.RequestObjectEncryptionEnc)
            && string.IsNullOrWhiteSpace(request.RequestObjectEncryptionAlg)) {
            throw InvalidEncryptionMetadata();
        }

        if (!string.IsNullOrWhiteSpace(request.RequestObjectEncryptionAlg)) {
            var method = request.RequestObjectEncryptionEnc ?? ContentEncryptionAlgorithms.Aes128CbcHmacSha256;
            if (!await decrypter.SupportsRegistrationAsync(request.RequestObjectEncryptionAlg, method, ct)) {
                throw InvalidEncryptionMetadata();
            }
        }

        return AdviseResult.Continue;
    }


    private static OAuthException InvalidEncryptionMetadata() {
        return new(OAuthErrors.InvalidClientMetadata, AuthorizationResources.INVALID_CLIENT_METADATA);
    }
}
