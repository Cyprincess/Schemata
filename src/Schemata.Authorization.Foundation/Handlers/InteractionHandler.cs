using System.Collections.Generic;
using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Handlers;

/// <summary>
///     Interaction Endpoint dispatcher. Resolves a keyed <see cref="IInteractionHandler" />
///     by the <c>code_type</c> URI in the request.
/// </summary>
public sealed class InteractionHandler(IServiceProvider sp) : InteractionEndpoint
{
    public override Task<AuthorizationResult> GetDetailsAsync(
        InteractRequest   request,
        string            issuer,
        CancellationToken ct
    ) {
        var handler = sp.GetKeyedService<IInteractionHandler>(request.CodeType);
        if (handler is null) {
            throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.NOT_SUPPORTED, new Dictionary<string, string?> { ["value"] = request.CodeType });
        }

        return handler.GetDetailsAsync(request, issuer, ct);
    }

    public override Task<AuthorizationResult> ApproveAsync(
        InteractRequest   request,
        ClaimsPrincipal   principal,
        string            issuer,
        AdviceContext     parent,
        CancellationToken ct,
        IBrowserSessionContext? browser = null
    ) {
        var handler = sp.GetKeyedService<IInteractionHandler>(request.CodeType);
        if (handler is null) {
            throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.NOT_SUPPORTED, new Dictionary<string, string?> { ["value"] = request.CodeType });
        }

        return handler.ApproveAsync(request, principal, issuer, parent, ct, browser);
    }

    public override Task DenyAsync(InteractRequest request, AdviceContext parent, CancellationToken ct, string? browserState = null) {
        var handler = sp.GetKeyedService<IInteractionHandler>(request.CodeType);
        if (handler is null) {
            throw new OAuthException(OAuthErrors.InvalidRequest, AuthorizationResources.NOT_SUPPORTED, new Dictionary<string, string?> { ["value"] = request.CodeType });
        }

        return handler.DenyAsync(request, parent, ct, browserState);
    }
}
