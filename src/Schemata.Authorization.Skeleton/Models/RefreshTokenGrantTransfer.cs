using System;

namespace Schemata.Authorization.Skeleton.Models;

/// <summary>
///     Immutable projection of a redeemed refresh-token predecessor passed to sign-in publication
///     for atomic family rotation.
/// </summary>
/// <param name="ReferenceId">The opaque reference identifier of the predecessor token.</param>
/// <param name="Family">The refresh-token family identifier, if established.</param>
/// <param name="Timestamp">The optimistic concurrency stamp observed when the predecessor was validated.</param>
public sealed record RefreshTokenGrantTransfer(
    string  ReferenceId,
    string? Family,
    Guid    Timestamp
);
