#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Skeleton.Entities;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Services;

/// <summary>Creates Nested JWT ID tokens using the registered client's public key.</summary>
public sealed class IdTokenResponseProtector<TSecurity>(
    ClientEncryptionKeyResolver<TSecurity> resolver,
    IOptions<SchemataAuthorizationOptions> options
) : IIdTokenResponseProtector
    where TSecurity : Schemata.Security.Skeleton.Entities.SchemataSecurity, new()
{
    private static readonly JsonWebTokenHandler Handler = new();

    /// <inheritdoc />
    public async Task<string> ProtectAsync(
        SchemataApplication application,
        string              signedToken,
        CancellationToken   ct = default
    ) {
        var algorithm = application.IdTokenEncryptedResponseAlg;
        if (string.IsNullOrWhiteSpace(algorithm)) {
            if (!string.IsNullOrWhiteSpace(application.IdTokenEncryptedResponseEnc)) {
                throw new InvalidOperationException("id_token_encrypted_response_enc requires id_token_encrypted_response_alg.");
            }
            return signedToken;
        }

        var method = string.IsNullOrWhiteSpace(application.IdTokenEncryptedResponseEnc)
            ? ContentEncryptionAlgorithms.Aes128CbcHmacSha256
            : application.IdTokenEncryptedResponseEnc;
        var policy = options.Value;
        if (!policy.SupportedIdTokenEncryptionAlgorithms.Contains(algorithm)
            || !policy.SupportedIdTokenEncryptionMethods.Contains(method)) {
            throw new InvalidOperationException("The negotiated ID token encryption algorithms are no longer supported.");
        }

        var credentials = await resolver.ResolveAsync(application, algorithm, method, ct);
        return Handler.EncryptToken(signedToken, credentials);
    }
}
