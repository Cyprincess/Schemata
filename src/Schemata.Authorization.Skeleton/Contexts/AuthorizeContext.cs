using System.Security.Claims;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;

namespace Schemata.Authorization.Skeleton.Contexts;

/// <summary>
///     Data carrier for the authorization endpoint pipeline.
///     Populated by the authorize handler and consumed by <see cref="Advisors.IAuthorizeAdvisor{TApplication}" />.
/// </summary>
public sealed class AuthorizeContext<TApplication>
    where TApplication : SchemataApplication
{
    /// <summary>Parsed authorization request parameters.</summary>
    public AuthorizeRequest? Request { get; set; }

    /// <summary>Browser session evidence and operations for this authorization request.</summary>
    public IBrowserSessionContext? Browser { get; init; }

    public string? DpopProof { get; set; }
    public AuthorizationResult? Result { get; set; }
    public string? ResolvedRequestUri { get; set; }
    public string? ResolvedParRequestUri { get; set; }
    public string? ResolvedRequestObject { get; set; }

    /// <summary>Resolved client application.</summary>
    public TApplication? Application { get; set; }

    /// <summary>Authenticated resource owner principal after successful authentication.</summary>
    public ClaimsPrincipal? Principal { get; set; }

    /// <summary>The validated callback URI after request normalization.</summary>
    public string? RedirectUri { get; set; }

    /// <summary>The state captured with the validated callback.</summary>
    public string? State { get; set; }

    /// <summary>The effective mode selected for the validated callback.</summary>
    public string? ResponseMode { get; set; }

    /// <summary>Current consent decision for this authorization request.</summary>
    public ConsentDecision ConsentDecision { get; set; }

    /// <summary>Whether the user must re-authenticate, e.g. due to an expired <c>max_age</c>.</summary>
    public bool RequireReauthentication { get; set; }

    /// <summary>OpenID Connect session management <c>session_state</c> value computed for this request.</summary>
    public string? SessionState { get; set; }
}

