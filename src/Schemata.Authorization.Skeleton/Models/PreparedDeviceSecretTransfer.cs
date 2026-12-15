using System;

namespace Schemata.Authorization.Skeleton.Models;

/// <summary>
///     Immutable projection of a newly prepared device-secret token passed from grant validation to
///     atomic token publication.
/// </summary>
/// <param name="Type">The token type discriminator.</param>
/// <param name="Status">The initial token lifecycle status.</param>
/// <param name="Format">The token representation format.</param>
/// <param name="ReferenceId">The opaque device-secret reference value.</param>
/// <param name="Payload">The serialized device-secret metadata payload.</param>
/// <param name="Application">The canonical name of the owning application.</param>
/// <param name="Authorization">The canonical name of the backing authorization, if any.</param>
/// <param name="Parent">The canonical name of the owning subject, if any.</param>
/// <param name="SessionId">The OP session identifier bound to the secret.</param>
/// <param name="DeviceId">The device identifier bound to the secret.</param>
/// <param name="ExpireTime">The UTC expiration timestamp.</param>
public sealed record PreparedDeviceSecretTransfer(
    string?   Type,
    string?   Status,
    string?   Format,
    string?   ReferenceId,
    string?   Payload,
    string?   Application,
    string?   Authorization,
    string?   Parent,
    string?   SessionId,
    string?   DeviceId,
    DateTime? ExpireTime
);

