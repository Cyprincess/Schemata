using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Authorization.Skeleton.Services;

/// <summary>
///     Provides precomputed <c>SHA-256</c> digests of authorized <c>{client_id} {origin}</c>
///     pairs for the OpenID Connect Session Management check-session iframe.
/// </summary>
public interface ICheckSessionOriginStore
{
    /// <summary>Returns lowercase hex-encoded <c>SHA-256($"{clientId} {origin}")</c> digests.</summary>
    Task<IReadOnlyCollection<string>> GetOriginDigestsAsync(CancellationToken ct = default);

    /// <summary>Clears any cached digests so the next read recomputes from current application state.</summary>
    void Invalidate();
}
