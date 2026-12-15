using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.IdentityModel.Tokens;

namespace Schemata.Authorization.Foundation.Services;

/// <summary>
///     The signing selection for one issuance operation, resolved once by
///     <c>TokenService&lt;TSecurity&gt;.BeginSigningAsync</c> and threaded through every token the
///     operation mints, so the JOSE signature and the hash claims bound to a token
///     (<c>at_hash</c>, <c>c_hash</c>, <c>ds_hash</c>) always derive from the same algorithm.
///     The context holds key leases until disposal; serialize every token before releasing it.
/// </summary>
public sealed class SigningContext : IAsyncDisposable
{
    internal SigningContext(
        SigningCredentials         signing,
        SigningCredentials         primary,
        EncryptingCredentials?     encrypting,
        TokenValidationParameters  validation,
        IReadOnlyList<IDisposable> leases
    ) {
        Signing    = signing;
        Primary    = primary;
        Encrypting = encrypting;
        Validation = validation;
        Leases     = leases;
    }

    /// <summary>
    ///     The negotiated signing credentials: the newest valid row serving the negotiated JWS
    ///     algorithm, or the issuer's primary row when no algorithm was negotiated.
    /// </summary>
    public SigningCredentials Signing { get; }

    /// <summary>
    ///     The issuer's primary signing credentials, taken from the newest valid signing row.
    ///     Access and refresh tokens sign with the primary selection; a client-registered
    ///     <c>id_token_signed_response_alg</c> governs ID tokens only (OIDC Registration §2).
    /// </summary>
    public SigningCredentials Primary { get; }

    /// <summary>The issuer's active encryption credentials, when a valid encryption row exists.</summary>
    public EncryptingCredentials? Encrypting { get; }

    /// <summary>The JWS algorithm of <see cref="Signing" />; hash-claim digest sizes follow it.</summary>
    public string Algorithm => Signing.Algorithm;

    internal TokenValidationParameters Validation { get; }

    private IReadOnlyList<IDisposable> Leases { get; }

    /// <inheritdoc />
    public ValueTask DisposeAsync() {
        ReleaseLeases(Leases);
        return ValueTask.CompletedTask;
    }

    internal static void ReleaseLeases(IEnumerable<IDisposable> leases) {
        foreach (var lease in leases) lease.Dispose();
    }
}
