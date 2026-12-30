using System.Threading;
using System.Threading.Tasks;
using Schemata.Push.Skeleton;

namespace Schemata.Push.WebPush;

/// <summary>Subscriber Push API encryption keys bound to one exact <see cref="PushEndpoint" /> version.</summary>
/// <param name="PublicKey">Base64url-encoded 65-octet X9.62 uncompressed P-256 public key (<c>p256dh</c>).</param>
/// <param name="AuthSecret">Base64url-encoded 16-octet authentication secret (<c>auth</c>).</param>
public sealed record WebPushCredentials(string PublicKey, string AuthSecret);

/// <summary>
///     Application-owned credential store returning the subscriber encryption keys for an exact
///     currently valid <see cref="PushEndpoint" /> binding version inside the active send scope.
/// </summary>
public interface IWebPushCredentials
{
    /// <summary>Retrieves the <see cref="WebPushCredentials" /> for <paramref name="endpoint" />.</summary>
    ValueTask<WebPushCredentials> GetAsync(PushEndpoint endpoint, CancellationToken ct = default);
}
