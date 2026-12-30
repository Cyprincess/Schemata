using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;

namespace Schemata.Authorization.Skeleton.Handlers;

/// <summary>
///     Manages user-facing interaction flows (consent, device verification, logout).
///     Each implementation is identified by its <see cref="CodeType" /> URI.
/// </summary>
public interface IInteractionHandler
{
    /// <summary>URI identifying the interaction type, e.g. device verification or consent flow.</summary>
    string CodeType { get; }

    /// <summary>Returns details about a pending interaction.</summary>
    Task<AuthorizationResult> GetDetailsAsync(InteractRequest request, string issuer, CancellationToken ct);

    /// <summary>Approves a pending interaction on behalf of the authenticated user.</summary>
    Task<AuthorizationResult> ApproveAsync(
        InteractRequest   request,
        ClaimsPrincipal   principal,
        string            issuer,
        AdviceContext     parent,
        CancellationToken ct,
        IBrowserSessionContext? browser = null
    );

    /// <summary>Denies a pending interaction.</summary>
    /// <param name="request">Interaction to deny.</param>
    /// <param name="parent">The current request execution context.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <param name="browserState">Current OP cookie state; empty if the cookie is absent, null if the host does not support OP state.</param>
    Task DenyAsync(InteractRequest request, AdviceContext parent, CancellationToken ct, string? browserState = null);
}
