using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Push.Skeleton;

/// <summary>
///     Single-target delivery provider (such as Web Push, Standard Webhooks, or CloudEvents). Each
///     invocation makes at most one attempt against one version-bound destination. Push selects
///     the audience and binds the endpoint before resolving the transport.
/// </summary>
public interface IPushTransport
{
    /// <summary>
    ///     Attempts delivery for one bound endpoint. Return <see cref="PushNotSent" /> when preflight
    ///     proves no request was sent; return plain <see cref="TransportResult" /> when a send was
    ///     attempted or may have been transmitted.
    /// </summary>
    ValueTask<TransportResult> TrySendAsync(PushAttempt attempt, CancellationToken ct = default);
}
